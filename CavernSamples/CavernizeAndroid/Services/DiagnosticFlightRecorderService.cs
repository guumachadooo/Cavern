using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;

using CavernizeAndroid.Audio;

using AudioEncoding = Android.Media.Encoding;
using Encoding = System.Text.Encoding;
using Path = System.IO.Path;
using Stream = System.IO.Stream;

namespace CavernizeAndroid.Services;

/// <summary>Lifecycle state of <see cref="DiagnosticFlightRecorderService"/>.</summary>
public enum FlightRecorderState {
    Idle = 0,
    Recording = 1,
    Finalizing = 2
}

/// <summary>Start options for an in-app diagnostic flight recording session.</summary>
public sealed class FlightRecorderStartOptions {
    public bool IncludeDuplexInput { get; init; }
    public bool IncludeVoiceNarration { get; init; }
    public bool CompressAudioToFlac { get; init; } = true;
    public double MaxDurationSeconds { get; init; } = DiagnosticAudioTapConfig.DefaultMaxDurationSeconds;
    public long MaxTotalBytes { get; init; } = DiagnosticAudioTapConfig.DefaultMaxTotalBytes;
    public AppSettingsStore SettingsStore { get; init; }
    public AndroidAudioOutput AudioOutput { get; init; }
    public string InitialScreen { get; init; } = "";
}

/// <summary>Live lightweight status snapshot for the floating pill timer and badges.</summary>
public sealed class FlightRecorderLiveStatus {
    public FlightRecorderState State { get; init; }
    public string ActiveRecordingId { get; init; } = "";
    public double ElapsedSeconds { get; init; }
    public int BookmarkCount { get; init; }
    public int EventCount { get; init; }
    public int ErrorCount { get; init; }
    public int WarnCount { get; init; }
    public int JankCount { get; init; }
    public int FrozenCount { get; init; }
    public int GlitchCount { get; init; }
    public long EstimatedBytes { get; init; }
    public bool IsAudioTapArmed { get; init; }
    public bool IsVoiceNarrationActive { get; init; }
    public long AudioOutputFrames { get; init; }
    public long AudioOverruns { get; init; }
}

/// <summary>File entry inside a saved <see cref="FlightRecordingManifest"/>.</summary>
public sealed class FlightRecordingFileEntry {
    public string Name { get; set; } = "";
    public long Bytes { get; set; }
}

/// <summary>Persisted metadata manifest (<c>manifest.json</c>) describing one named diagnostic bug bundle.</summary>
public sealed class FlightRecordingManifest {
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Notes { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
    public string StoppedUtc { get; set; } = "";
    public double DurationSeconds { get; set; }
    public string AppVersion { get; set; } = "";
    public long AppBuild { get; set; }
    public string DeviceModel { get; set; } = "";
    public string AndroidRelease { get; set; } = "";
    public int SdkInt { get; set; }
    public bool StoppedByCap { get; set; }
    public string CapReason { get; set; } = "";
    public bool FlacCompressed { get; set; }
    public string AudioOutputFile { get; set; } = "";
    public string AudioInputFile { get; set; } = "";
    public string VoiceNarrationFile { get; set; } = "";
    public double VoiceNarrationStartOffsetSeconds { get; set; }
    public string VoiceNarrationDevice { get; set; } = "";
    public string VoiceNarrationStatus { get; set; } = "";
    public int EventCount { get; set; }
    public int DroppedEventCount { get; set; }
    public int BookmarkCount { get; set; }
    public int LogLineCount { get; set; }
    public int ErrorCount { get; set; }
    public int WarnCount { get; set; }
    public int JankCount { get; set; }
    public int FrozenCount { get; set; }
    public int GlitchWindows { get; set; }
    public int DropoutEvents { get; set; }
    public long NanInfSamples { get; set; }
    public long ClipSamples { get; set; }
    public long AudioOverruns { get; set; }
    public float IntegratedLufs { get; set; } = float.NaN;
    public float MaxTruePeakDbtp { get; set; } = -120f;
    public int AudioSampleRate { get; set; }
    public double AudioDurationSeconds { get; set; }
    public long TotalBytes { get; set; }
    public List<FlightRecordingFileEntry> Files { get; set; } = [];
}

/// <summary>
/// Unified monotonic-clock in-app diagnostic flight recorder (W64.1):
/// tees <see cref="AppLogger.LineLogged"/> (strictly outside logger lock), <see cref="AndroidRuntimeTelemetry.FrameJankObserved"/>,
/// user/UI/DSP timeline events, post-DSP rendered PCM audio (and optional active duplex input) via
/// <see cref="DiagnosticAudioTapWriter"/>, and post-stop own-UID Android <c>logcat</c> into confined named bundles under
/// <c>&lt;FilesDir&gt;/bug_recordings/&lt;id&gt;/</c> with strict 180 s / 60 MB ceilings and secret redaction.
/// </summary>
public static class DiagnosticFlightRecorderService {
    const string RecordingsFolderName = "bug_recordings";
    const int MaxQueuedEvents = 4096;
    const int MaxQueuedLogLines = 4096;
    const int BackgroundDrainCadenceMs = 40;

    static readonly JsonSerializerOptions JsonPretty = new() { WriteIndented = true };
    static readonly JsonSerializerOptions JsonCaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    static readonly object lifecycleLock = new();
    static readonly SemaphoreSlim stopGate = new(1, 1);

    // Hot-path lock-free state accessed by RT audio, AppLogger, FrameMetrics, and UI event hooks
    static DiagnosticAudioTapWriter activeAudioTap;
    static int stateInt = (int)FlightRecorderState.Idle;
    static int recordingFlag;
    static bool hooksRegistered;

    static Context cachedAppContext;
    static string recordingsRootDir = "";

    // Active recording session state (mutated only under lifecycleLock or background drainer)
    static ActiveSession currentSession;

    /// <summary>Raised when recorder transitions between Idle, Recording, and Finalizing.</summary>
    public static event Action<FlightRecorderState, string> StateChanged;

    /// <summary>Raised when a recording auto-stops at the 180 s or 60 MB ceiling and finishes sealing.</summary>
    public static event Action<FlightRecordingManifest> RecordingAutoStopped;

    /// <summary>Current lifecycle state.</summary>
    public static FlightRecorderState State => (FlightRecorderState)Volatile.Read(ref stateInt);

    /// <summary>True only while actively recording events and audio.</summary>
    public static bool IsRecording => Volatile.Read(ref recordingFlag) != 0;

    /// <summary>Confined app-private root directory (<c>&lt;FilesDir&gt;/bug_recordings</c>).</summary>
    public static string RecordingsRootDirectory {
        get {
            EnsureRootDirResolved(null);
            return recordingsRootDir;
        }
    }

    /// <summary>
    /// Zero-GC, zero-lock RT audio output tap invoked from <see cref="AndroidAudioOutput"/> before hardware write.
    /// Single volatile load + null-check (~1 ns) when idle.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TapOutputBlock(float[] interleavedStereo, int frameOffset, int frameCount, int sampleRate) {
        DiagnosticAudioTapWriter tap = Volatile.Read(ref activeAudioTap);
        if (tap != null) {
            tap.TryTapOutputFrames(interleavedStereo, frameOffset, frameCount, sampleRate);
        }
    }

    /// <summary>
    /// Zero-GC, zero-lock RT audio duplex input tap invoked from <see cref="AndroidAudioOutput"/> when active capture frames arrive.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TapInputBlock(float[] interleavedStereo, int frameOffset, int frameCount, int sampleRate) {
        DiagnosticAudioTapWriter tap = Volatile.Read(ref activeAudioTap);
        if (tap != null) {
            tap.TryTapInputFrames(interleavedStereo, frameOffset, frameCount, sampleRate);
        }
    }

    /// <summary>
    /// Immediately disarms the RT audio tap (kill-switch <c>W64-RT-01</c>) while leaving text/timeline capture intact.
    /// </summary>
    public static void DisarmAudioTapEmergency(string reason) {
        DiagnosticAudioTapWriter tap = Interlocked.Exchange(ref activeAudioTap, null);
        tap?.Disarm();
        RecordEvent("warn", "RT_KILL", $"Audio tap disarmed: {reason}");
    }

    /// <summary>Starts a new diagnostic flight recording session.</summary>
    public static (bool ok, string recordingId, string error) StartRecording(
        Context context,
        FlightRecorderStartOptions options = null) {
        Context appCtx = context?.ApplicationContext ?? context ?? cachedAppContext ?? Android.App.Application.Context;
        if (appCtx == null) {
            return (false, "", "Android Context unavailable.");
        }
        EnsureRootDirResolved(appCtx);
        EnsureGlobalHooksRegistered();

        FlightRecorderStartOptions opts = options ?? new FlightRecorderStartOptions();
        string recId;
        ActiveSession session;

        lock (lifecycleLock) {
            if (State != FlightRecorderState.Idle || currentSession != null) {
                return (false, currentSession?.Id ?? "", "A diagnostic recording is already active or finalizing.");
            }

            DateTime nowUtc = DateTime.UtcNow;
            string shortUid = Guid.NewGuid().ToString("N")[..6];
            recId = $"{nowUtc:yyyyMMdd_HHmmss}_{shortUid}";
            if (!DiagnosticRecorderSecurity.TryResolveSafeBundlePath(recordingsRootDir, recId, "", out string bundleDir)) {
                return (false, "", "Failed to resolve safe recording directory.");
            }
            if (!AndroidFileHelper.HasSufficientFreeSpace(bundleDir, 128L * 1024L * 1024L, out _, out string spaceErr)) {
                return (false, "", string.IsNullOrWhiteSpace(spaceErr) ? "Insufficient free storage to start diagnostic recording." : spaceErr);
            }

            try {
                Directory.CreateDirectory(bundleDir);
            } catch (Exception ex) {
                return (false, "", $"Failed to create recording directory: {ex.Message}");
            }

            long maxBytes = Math.Clamp(
                opts.MaxTotalBytes > 0L ? opts.MaxTotalBytes : DiagnosticAudioTapConfig.DefaultMaxTotalBytes,
                65536L,
                DiagnosticAudioTapConfig.DefaultMaxTotalBytes);
            double maxDur = Math.Clamp(
                opts.MaxDurationSeconds > 0.0 ? opts.MaxDurationSeconds : DiagnosticAudioTapConfig.DefaultMaxDurationSeconds,
                1.0,
                DiagnosticAudioTapConfig.DefaultMaxDurationSeconds);

            session = new ActiveSession(appCtx, recId, bundleDir, nowUtc, opts, maxDur, maxBytes);
            int initSr = opts.AudioOutput != null ? Math.Clamp(opts.AudioOutput.ActiveCaptureSampleRate, 8000, 192000) : 48000;

            DiagnosticAudioTapWriter tap = new(new DiagnosticAudioTapConfig {
                BundleDirectory = bundleDir,
                InitialSampleRate = initSr,
                IncludeDuplexInput = opts.IncludeDuplexInput,
                MaxDurationSeconds = maxDur,
                MaxTotalBytes = maxBytes,
                DrainCadenceMs = BackgroundDrainCadenceMs,
                ApplyBackgroundThreadQoS = AndroidRuntimeTelemetry.ApplyBackgroundThreadQoS,
                ExternalBundleBytesProvider = () => session.EstimatedTextBytes,
                OnCapReached = reason => OnSessionCapReached(session, reason)
            },
            onWriteError: msg => {
                AppLogger.Warn("RECORDER", $"DiagnosticAudioTapWriter I/O error: {msg}");
                OnSessionCapReached(session, "enospc");
            });

            session.AudioTap = tap;
            currentSession = session;

            try {
                session.StartBackgroundWriter();
                tap.Start();
            } catch (Exception ex) {
                Volatile.Write(ref recordingFlag, 0);
                Volatile.Write(ref activeAudioTap, null);
                currentSession = null;
                try { tap.Dispose(); } catch { }
                try { session.AbortAndDispose(); } catch { }
                return (false, "", $"Failed to start recorder streams: {ex.Message}");
            }

            Volatile.Write(ref activeAudioTap, tap);
            Volatile.Write(ref stateInt, (int)FlightRecorderState.Recording);
            Volatile.Write(ref recordingFlag, 1);

            if (opts.IncludeVoiceNarration) {
                PhoneMicNarrationCapture voice = new(session);
                session.VoiceCapture = voice;
                voice.Start();
            }
        }

        // Capture start snapshot off UI thread so Start tap stays <1 ms
        _ = Task.Run(() => WriteStartTelemetrySnapshot(session));

        RecordEvent(
            "session_start",
            "RECORDER",
            $"Recording started (id={recId}, includeDuplexInput={opts.IncludeDuplexInput}, includeVoiceNarration={opts.IncludeVoiceNarration}, screen='{opts.InitialScreen}')");
        AppLogger.Info("RECORDER", $"DiagnosticFlightRecorder started id={recId} (duplexIn={opts.IncludeDuplexInput}, voice={opts.IncludeVoiceNarration}, cap={session.MaxDurationSeconds:0}s/{session.MaxTotalBytes / (1024 * 1024)}MB)");
        NotifyStateChanged(FlightRecorderState.Recording, recId);
        return (true, recId, "");
    }

    /// <summary>
    /// Enqueues a structured monotonic-clock event into <c>timeline.jsonl</c> with zero locks and zero UI disk I/O.
    /// Safe to invoke from 120 Hz UI touch/search/morph hooks or background DSP callbacks.
    /// </summary>
    public static void RecordEvent(string kind, string tag, string message, string dataJson = null) {
        if (Volatile.Read(ref recordingFlag) == 0) {
            return;
        }
        ActiveSession s = Volatile.Read(ref currentSession);
        s?.EnqueueEvent(kind, tag, message, dataJson);
    }

    /// <summary>Marks a user-initiated bug moment bookmark with exact monotonic and audio timestamps.</summary>
    public static int AddBookmark(string label = null) {
        if (Volatile.Read(ref recordingFlag) == 0) {
            return 0;
        }
        ActiveSession s = Volatile.Read(ref currentSession);
        if (s == null) {
            return 0;
        }
        int num = s.IncrementBookmarkCount();
        string cleanLabel = string.IsNullOrWhiteSpace(label) ? $"Bookmark #{num}" : label.Trim();
        s.EnqueueEvent("bookmark", "USER", cleanLabel, null);
        return num;
    }

    /// <summary>Returns a lightweight point-in-time status snapshot for the floating overlay HUD.</summary>
    public static FlightRecorderLiveStatus GetLiveStatus() {
        ActiveSession s = Volatile.Read(ref currentSession);
        DiagnosticAudioTapWriter tap = Volatile.Read(ref activeAudioTap);
        if (s == null) {
            return new FlightRecorderLiveStatus {
                State = State
            };
        }
        return new FlightRecorderLiveStatus {
            State = State,
            ActiveRecordingId = s.Id,
            ElapsedSeconds = Math.Round(s.ElapsedSeconds, 2),
            BookmarkCount = s.BookmarkCount,
            EventCount = s.EventCount,
            ErrorCount = s.ErrorCount,
            WarnCount = s.WarnCount,
            JankCount = s.JankCount,
            FrozenCount = s.FrozenCount,
            GlitchCount = tap != null ? tap.TotalGlitchWindows : 0,
            EstimatedBytes = s.EstimatedTextBytes + (tap != null ? tap.TotalAudioBytesWritten : 0L),
            IsAudioTapArmed = tap != null && tap.IsArmed,
            IsVoiceNarrationActive = s.VoiceCapture != null && s.VoiceCapture.IsActive,
            AudioOutputFrames = tap != null ? tap.TotalOutputFramesWritten : 0L,
            AudioOverruns = tap != null ? tap.OutputOverrunCount : 0L
        };
    }

    /// <summary>
    /// Stops the active recording, drains all audio/text rings, captures post-stop own-UID logcat and telemetry,
    /// optionally compresses PCM16 WAV to lossless FLAC (falling back to WAV on failure), and seals <c>manifest.json</c>.
    /// </summary>
    public static async Task<FlightRecordingManifest> StopRecordingAsync(
        string autoStopReason = null,
        CancellationToken ct = default) {
        await stopGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            ActiveSession session;
            DiagnosticAudioTapWriter tap;

            lock (lifecycleLock) {
                session = currentSession;
                if (session == null || State == FlightRecorderState.Idle) {
                    return null;
                }
                if (State == FlightRecorderState.Finalizing) {
                    return null;
                }
                Volatile.Write(ref recordingFlag, 0);
                Volatile.Write(ref stateInt, (int)FlightRecorderState.Finalizing);
                tap = Interlocked.Exchange(ref activeAudioTap, null);
                tap?.Disarm();
            }

            NotifyStateChanged(FlightRecorderState.Finalizing, session.Id);

            try {
                if (!string.IsNullOrEmpty(autoStopReason)) {
                    session.MarkAutoStopped(autoStopReason);
                    session.EnqueueEventUnchecked("cap_reached", "RECORDER", $"Auto-stopped by safety ceiling: {autoStopReason}", null);
                }
                session.EnqueueEventUnchecked(
                    "session_stop",
                    "RECORDER",
                    $"Recording stopping after {session.ElapsedSeconds:0.00}s",
                    null);

                // 1. Drain and finalize audio tap, phone-mic voice narration & text/timeline writers off UI thread
                DiagnosticAudioTapSummary audioSummary = null;
                if (tap != null) {
                    audioSummary = await Task.Run(() => {
                        try {
                            return tap.StopAndFinalize();
                        } finally {
                            tap.Dispose();
                        }
                    }, CancellationToken.None).ConfigureAwait(false);
                }

                VoiceCaptureSummary voiceSummary = default;
                if (session.VoiceCapture != null) {
                    PhoneMicNarrationCapture vc = session.VoiceCapture;
                    voiceSummary = await Task.Run(() => {
                        try {
                            return vc.StopAndFinalize();
                        } finally {
                            vc.Dispose();
                        }
                    }, CancellationToken.None).ConfigureAwait(false);
                }

                await Task.Run(() => session.StopAndDrainTextWriters(), CancellationToken.None).ConfigureAwait(false);

                // 2. Capture post-stop telemetry snapshot and own-UID logcat (bounded & redacted)
                await Task.Run(() => WriteStopTelemetrySnapshot(session), CancellationToken.None).ConfigureAwait(false);
                await CaptureOwnLogcatSliceAsync(session, ct).ConfigureAwait(false);

                // 3. Optional lossless FLAC compression (degraded floor: keep WAV intact if FFmpeg unavailable or fails)
                bool flacCompressed = false;
                string finalAudioOutputFile = audioSummary != null && audioSummary.OutputCaptured
                    ? Path.GetFileName(audioSummary.OutputWavPath)
                    : "";
                string finalAudioInputFile = audioSummary != null && audioSummary.InputCaptured
                    ? Path.GetFileName(audioSummary.InputWavPath)
                    : "";

                if (session.Options.CompressAudioToFlac &&
                    audioSummary != null &&
                    audioSummary.OutputCaptured &&
                    File.Exists(audioSummary.OutputWavPath)) {
                    (bool okFlac, string flacFileName) = await Task.Run(
                        () => TryCompressWavToFlac(session.AppContext, audioSummary.OutputWavPath),
                        CancellationToken.None).ConfigureAwait(false);
                    if (okFlac && !string.IsNullOrEmpty(flacFileName)) {
                        flacCompressed = true;
                        finalAudioOutputFile = flacFileName;
                    }
                }

                string finalVoiceFile = "";
                string finalVoiceStatus = voiceSummary.Status ?? "";
                if (!string.IsNullOrEmpty(voiceSummary.WavPath) && File.Exists(voiceSummary.WavPath)) {
                    (string compressedVoiceFile, string compressedStatus) = await Task.Run(
                        () => TryCompressVoiceNarration(session.AppContext, voiceSummary.WavPath),
                        CancellationToken.None).ConfigureAwait(false);
                    finalVoiceFile = compressedVoiceFile;
                    if (!string.IsNullOrEmpty(compressedStatus)) {
                        finalVoiceStatus = compressedStatus;
                    }
                }

                // 4. Build & persist manifest.json
                FlightRecordingManifest manifest = BuildAndWriteManifest(
                    session,
                    audioSummary,
                    flacCompressed,
                    finalAudioOutputFile,
                    finalAudioInputFile,
                    finalVoiceFile,
                    voiceSummary.StartOffsetSeconds,
                    voiceSummary.DeviceLabel,
                    finalVoiceStatus);

                AppLogger.Info(
                    "RECORDER",
                    $"DiagnosticFlightRecorder sealed id={manifest.Id} dur={manifest.DurationSeconds:0.0}s " +
                    $"bytes={manifest.TotalBytes / 1024}KB events={manifest.EventCount} jank={manifest.JankCount} glitches={manifest.GlitchWindows}");
                return manifest;
            } finally {
                lock (lifecycleLock) {
                    currentSession = null;
                    Volatile.Write(ref stateInt, (int)FlightRecorderState.Idle);
                }
                NotifyStateChanged(FlightRecorderState.Idle, session.Id);
            }
        } finally {
            stopGate.Release();
        }
    }

    /// <summary>Updates the human-readable bug title and optional notes on a saved recording bundle.</summary>
    public static (bool ok, FlightRecordingManifest updated, string error) RenameRecording(
        string recordingId,
        string newName,
        string notes = null) {
        EnsureRootDirResolved(null);
        if (!DiagnosticRecorderSecurity.TryResolveSafeBundlePath(recordingsRootDir, recordingId, "manifest.json", out string manifestPath)) {
            return (false, null, "Invalid recording ID.");
        }
        if (!File.Exists(manifestPath)) {
            return (false, null, "Recording manifest not found.");
        }
        try {
            string raw = File.ReadAllText(manifestPath, Encoding.UTF8);
            FlightRecordingManifest manifest = JsonSerializer.Deserialize<FlightRecordingManifest>(raw, JsonCaseInsensitive);
            if (manifest == null) {
                return (false, null, "Manifest could not be parsed.");
            }
            manifest.Name = DiagnosticRecorderSecurity.SanitizeRecordingTitle(newName, manifest.Name);
            if (notes != null) {
                string cleanNotes = DiagnosticRecorderSecurity.SanitizeText(notes).Trim();
                manifest.Notes = cleanNotes.Length > 1000 ? cleanNotes[..1000] : cleanNotes;
            }
            WriteManifestAtomic(manifestPath, manifest);
            return (true, manifest, "");
        } catch (Exception ex) {
            return (false, null, $"Rename failed: {ex.Message}");
        }
    }

    /// <summary>Deletes a confined saved recording bundle directory cleanly (never allows deleting an active recording).</summary>
    public static (bool ok, string error) DeleteRecording(string recordingId) {
        EnsureRootDirResolved(null);
        ActiveSession active = Volatile.Read(ref currentSession);
        if (active != null && string.Equals(active.Id, recordingId, StringComparison.Ordinal)) {
            return (false, "Cannot delete an active recording.");
        }
        if (!DiagnosticRecorderSecurity.TryResolveSafeBundlePath(recordingsRootDir, recordingId, "", out string bundleDir)) {
            return (false, "Invalid recording ID.");
        }
        if (!Directory.Exists(bundleDir)) {
            return (false, "Recording not found.");
        }
        try {
            Directory.Delete(bundleDir, recursive: true);
            return (true, "");
        } catch (Exception ex) {
            return (false, $"Delete failed: {ex.Message}");
        }
    }

    /// <summary>Lists all saved diagnostic recording manifests ordered newest-first.</summary>
    public static List<FlightRecordingManifest> ListRecordings(Context context = null) {
        EnsureRootDirResolved(context);
        List<FlightRecordingManifest> results = [];
        if (string.IsNullOrEmpty(recordingsRootDir) || !Directory.Exists(recordingsRootDir)) {
            return results;
        }
        try {
            foreach (string dir in Directory.EnumerateDirectories(recordingsRootDir)) {
                string id = Path.GetFileName(dir);
                if (!DiagnosticRecorderSecurity.IsValidRecordingId(id)) {
                    continue;
                }
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) {
                    continue;
                }
                try {
                    string json = File.ReadAllText(manifestPath, Encoding.UTF8);
                    FlightRecordingManifest m = JsonSerializer.Deserialize<FlightRecordingManifest>(json, JsonCaseInsensitive);
                    if (m != null && !string.IsNullOrEmpty(m.Id)) {
                        results.Add(m);
                    }
                } catch {
                    // Skip unreadable partial bundle
                }
            }
        } catch {
            // Best-effort listing
        }
        results.Sort((a, b) => string.CompareOrdinal(b.CreatedUtc ?? b.Id, a.CreatedUtc ?? a.Id));
        return results;
    }

    /// <summary>Resolves a safe file path inside a saved recording bundle (rejects any path traversal).</summary>
    public static bool TryGetBundleFilePath(string recordingId, string relativeFileName, out string fullPath, Context context = null) {
        EnsureRootDirResolved(context);
        return DiagnosticRecorderSecurity.TryResolveSafeBundlePath(recordingsRootDir, recordingId, relativeFileName, out fullPath);
    }

    /// <summary>
    /// Builds a bounded (<c>&lt;= 900 KB</c>), redacted text forensic brief combining manifest, audio glitch/jank
    /// highlights, timeline, AppLogger slice, and own-UID logcat for instant AI pull or cloud upload.
    /// </summary>
    public static string BuildRecordingSummaryText(string recordingId, int maxBytes = 880 * 1024, Context context = null) {
        EnsureRootDirResolved(context);
        if (!DiagnosticRecorderSecurity.TryResolveSafeBundlePath(recordingsRootDir, recordingId, "", out string bundleDir) ||
            !Directory.Exists(bundleDir)) {
            return "";
        }

        int cap = Math.Clamp(maxBytes, 16 * 1024, 920 * 1024);
        StringBuilder sb = new(Math.Min(cap, 65536));

        void AppendSection(string title, string fileName, int sectionMaxChars) {
            if (sb.Length >= cap - 256) {
                return;
            }
            string path = Path.Combine(bundleDir, fileName);
            if (!File.Exists(path)) {
                return;
            }
            try {
                string raw = ReadBoundedUtf8(path, Math.Min(sectionMaxChars, cap - sb.Length - 128));
                if (string.IsNullOrWhiteSpace(raw)) {
                    return;
                }
                sb.AppendLine($"===== {title} ({fileName}) =====");
                sb.AppendLine(DiagnosticRecorderSecurity.SanitizeText(raw));
                sb.AppendLine();
            } catch {
                // Skip unreadable section
            }
        }

        AppendSection("MANIFEST", "manifest.json", 24 * 1024);
        AppendSection("SNAPSHOT_START", "snapshot_start.json", 40 * 1024);
        AppendSection("SNAPSHOT_STOP", "snapshot_stop.json", 40 * 1024);
        AppendSection("OUTPUT_METRICS_JSONL", "output_metrics.jsonl", 180 * 1024);
        AppendSection("TIMELINE_JSONL", "timeline.jsonl", 260 * 1024);
        AppendSection("APPLOGGER_SLICE", "applogger_slice.txt", 220 * 1024);
        AppendSection("LOGCAT_SLICE", "logcat_slice.txt", 110 * 1024);

        return sb.ToString();
    }

    /// <summary>Creates a shareable <c>.zip</c> archive of a saved recording bundle in app cache off the UI thread.</summary>
    public static Task<string> CreateShareableZipAsync(Context context, string recordingId, CancellationToken ct = default) {
        EnsureRootDirResolved(context);
        return Task.Run(() => {
            if (!DiagnosticRecorderSecurity.TryResolveSafeBundlePath(recordingsRootDir, recordingId, "", out string bundleDir) ||
                !Directory.Exists(bundleDir)) {
                return "";
            }
            Context ctx = context ?? cachedAppContext ?? Android.App.Application.Context;
            string exportDir = Path.Combine(ctx?.CacheDir?.AbsolutePath ?? Path.GetTempPath(), "bug_recording_exports");
            Directory.CreateDirectory(exportDir);
            string zipPath = Path.Combine(exportDir, $"cavernize_bug_{recordingId}.zip");
            if (File.Exists(zipPath)) {
                File.Delete(zipPath);
            }
            try {
                using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                foreach (string file in Directory.EnumerateFiles(bundleDir)) {
                    ct.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(file);
                    CompressionLevel level = (name.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ||
                                              name.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
                                              name.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
                        ? CompressionLevel.NoCompression
                        : CompressionLevel.Fastest;
                    archive.CreateEntryFromFile(file, name, level);
                }
                return zipPath;
            } catch {
                try {
                    if (File.Exists(zipPath)) {
                        File.Delete(zipPath);
                    }
                } catch {
                    // Ignore partial zip cleanup error
                }
                throw;
            }
        }, ct);
    }

    static void OnSessionCapReached(ActiveSession session, string reason) {
        if (session == null || !ReferenceEquals(Volatile.Read(ref currentSession), session)) {
            return;
        }
        _ = Task.Run(async () => {
            try {
                FlightRecordingManifest manifest = await StopRecordingAsync(autoStopReason: reason).ConfigureAwait(false);
                if (manifest != null) {
                    try {
                        RecordingAutoStopped?.Invoke(manifest);
                    } catch {
                        // Never crash background cap handler
                    }
                }
            } catch {
                // Ignore secondary stop errors
            }
        });
    }

    static void EnsureRootDirResolved(Context context) {
        if (context != null) {
            cachedAppContext = context.ApplicationContext ?? context;
        }
        if (!string.IsNullOrEmpty(recordingsRootDir)) {
            return;
        }
        Context ctx = cachedAppContext ?? Android.App.Application.Context;
        string baseDir = ctx?.FilesDir?.AbsolutePath ?? Path.GetTempPath();
        recordingsRootDir = Path.Combine(baseDir, RecordingsFolderName);
    }

    static void EnsureGlobalHooksRegistered() {
        lock (lifecycleLock) {
            if (hooksRegistered) {
                return;
            }
            hooksRegistered = true;
            AppLogger.LineLogged += OnAppLoggerLine;
            AndroidRuntimeTelemetry.FrameJankObserved += OnFrameJankObserved;
        }
    }

    // Invoked strictly OUTSIDE AppLogger.sync -> lock-free enqueue only (zero AB-BA deadlock risk)
    static void OnAppLoggerLine(string level, string category, string safeMessage, string formattedLine) {
        if (Volatile.Read(ref recordingFlag) == 0) {
            return;
        }
        ActiveSession s = Volatile.Read(ref currentSession);
        if (s == null) {
            return;
        }
        s.EnqueueLogLine(level, category, safeMessage, formattedLine);
    }

    // Invoked on CavernizeFrameMetrics background HandlerThread strictly outside frameLock
    static void OnFrameJankObserved(
        double totalMs,
        double cpuMs,
        bool missedDeadline,
        int droppedCount,
        bool isFrozen,
        float refreshRateHz) {
        if (Volatile.Read(ref recordingFlag) == 0) {
            return;
        }
        ActiveSession s = Volatile.Read(ref currentSession);
        if (s == null) {
            return;
        }
        s.RecordJankFrame(totalMs, cpuMs, missedDeadline, droppedCount, isFrozen, refreshRateHz);
    }

    static void WriteStartTelemetrySnapshot(ActiveSession session) {
        WriteTelemetrySnapshot(session, "snapshot_start.json");
    }

    static void WriteStopTelemetrySnapshot(ActiveSession session) {
        WriteTelemetrySnapshot(session, "snapshot_stop.json");
    }

    static void WriteTelemetrySnapshot(ActiveSession session, string fileName) {
        try {
            string appSummary = AppLogger.BuildDiagnosticSummaryJson(session.AppContext, session.Options.SettingsStore);
            string rtJson = AndroidRuntimeTelemetry.BuildRuntimeTelemetryJson(
                session.AppContext,
                session.Options.AudioOutput,
                maxExitReasons: 5);
            string combined = $"{{\n  \"capturedAtUtc\": \"{DateTime.UtcNow:O}\",\n  \"elapsedSec\": {session.ElapsedSeconds.ToString("0.000", CultureInfo.InvariantCulture)},\n  \"appSummary\": {appSummary},\n  \"runtimeTelemetry\": {rtJson}\n}}";
            string safe = DiagnosticRecorderSecurity.SanitizeText(combined);
            long bytes = Encoding.UTF8.GetByteCount(safe);
            if (session.TryReserveExtraBytes(bytes)) {
                File.WriteAllText(Path.Combine(session.BundleDir, fileName), safe, Encoding.UTF8);
            }
        } catch {
            // Best-effort snapshot
        }
    }

    static async Task CaptureOwnLogcatSliceAsync(ActiveSession session, CancellationToken ct) {
        try {
            (bool okMain, string mainJson) = await LiveChaosBugHunter.ReadOwnLogcatAsync(500, "I", "main", ct).ConfigureAwait(false);
            (bool okCrash, string crashJson) = await LiveChaosBugHunter.ReadOwnLogcatAsync(120, "W", "crash", ct).ConfigureAwait(false);

            StringBuilder sb = new();
            sb.AppendLine($"# Own-UID Logcat Slice | id={session.Id} | capturedUtc={DateTime.UtcNow:O}");
            if (okMain && !string.IsNullOrWhiteSpace(mainJson)) {
                sb.AppendLine("## main");
                sb.AppendLine(ExtractLogcatOutput(mainJson));
            }
            if (okCrash && !string.IsNullOrWhiteSpace(crashJson)) {
                string crashOut = ExtractLogcatOutput(crashJson);
                if (!string.IsNullOrWhiteSpace(crashOut)) {
                    sb.AppendLine("## crash");
                    sb.AppendLine(crashOut);
                }
            }
            string safe = DiagnosticRecorderSecurity.SanitizeText(sb.ToString());
            long bytes = Encoding.UTF8.GetByteCount(safe);
            if (bytes > 0 && session.TryReserveExtraBytes(bytes)) {
                File.WriteAllText(Path.Combine(session.BundleDir, "logcat_slice.txt"), safe, Encoding.UTF8);
            }
        } catch {
            // Best-effort own-UID logcat capture
        }
    }

    static string ExtractLogcatOutput(string json) {
        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("output", out JsonElement outEl) && outEl.ValueKind == JsonValueKind.String) {
                return outEl.GetString() ?? "";
            }
        } catch {
            // Fall back to raw text
        }
        return json ?? "";
    }

    static (bool ok, string flacFileName) TryCompressWavToFlac(Context context, string wavPath) {
        string flacPath = Path.ChangeExtension(wavPath, ".flac");
        bool ok = TryRunFfmpegAudioEncode(
            context,
            wavPath,
            flacPath,
            ["-c:a", "flac", "-compression_level", "5"],
            minOutputBytes: 1024L);
        return ok ? (true, Path.GetFileName(flacPath)) : (false, "");
    }

    static (string fileName, string status) TryCompressVoiceNarration(Context context, string wavPath) {
        string oggPath = Path.ChangeExtension(wavPath, ".ogg");
        if (TryRunFfmpegAudioEncode(
                context,
                wavPath,
                oggPath,
                ["-c:a", "libopus", "-b:a", "24k", "-vbr", "on", "-application", "voip", "-ac", "1", "-ar", "16000"],
                minOutputBytes: 512L)) {
            return (Path.GetFileName(oggPath), "opus");
        }
        string m4aPath = Path.ChangeExtension(wavPath, ".m4a");
        if (TryRunFfmpegAudioEncode(
                context,
                wavPath,
                m4aPath,
                ["-c:a", "aac", "-b:a", "32k", "-ac", "1", "-ar", "16000", "-movflags", "+faststart"],
                minOutputBytes: 512L)) {
            return (Path.GetFileName(m4aPath), "aac");
        }
        return (Path.GetFileName(wavPath), "wav_fallback");
    }

    static bool TryRunFfmpegAudioEncode(
        Context context,
        string wavPath,
        string outPath,
        string[] codecArgs,
        long minOutputBytes) {
        try {
            string ffmpegPath = FFmpegInstallerService.ResolveExistingFFmpegPath(context, null);
            if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(ffmpegPath) || !File.Exists(wavPath)) {
                return false;
            }
            ProcessStartInfo psi = new() {
                FileName = ffmpegPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(wavPath);
            for (int i = 0; i < codecArgs.Length; i++) {
                psi.ArgumentList.Add(codecArgs[i]);
            }
            psi.ArgumentList.Add(outPath);

            (int exitCode, _, _) = FFmpegInstallerService.RunProcessSafe(psi, timeoutMs: 25000);
            if (exitCode == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > minOutputBytes) {
                try {
                    File.Delete(wavPath);
                } catch {
                    // Keep compressed file as primary
                }
                return true;
            }
            try {
                if (File.Exists(outPath)) {
                    File.Delete(outPath);
                }
            } catch {
                // Ignore partial output cleanup error
            }
            return false;
        } catch {
            return false;
        }
    }

    static FlightRecordingManifest BuildAndWriteManifest(
        ActiveSession session,
        DiagnosticAudioTapSummary audio,
        bool flacCompressed,
        string audioOutFile,
        string audioInFile,
        string voiceNarrationFile,
        double voiceNarrationStartOffsetSeconds,
        string voiceNarrationDevice,
        string voiceNarrationStatus) {
        (string ver, long buildCode) = AppUpdateService.GetInstalledVersion(session.AppContext);
        List<FlightRecordingFileEntry> files = [];
        long totalBytes = 0L;
        try {
            foreach (string path in Directory.EnumerateFiles(session.BundleDir)) {
                string name = Path.GetFileName(path);
                if (string.Equals(name, "manifest.json", StringComparison.Ordinal)) {
                    continue;
                }
                long len = new FileInfo(path).Length;
                totalBytes += len;
                files.Add(new FlightRecordingFileEntry { Name = name, Bytes = len });
            }
            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        } catch {
            // Best-effort file inventory
        }

        string defaultTitle = $"Recording {session.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        bool stoppedByCap = session.StoppedByCap || (audio?.StoppedByCap ?? false);
        string capReason = !string.IsNullOrEmpty(session.CapReason)
            ? session.CapReason
            : (audio?.CapReason ?? "");

        FlightRecordingManifest manifest = new() {
            SchemaVersion = 1,
            Id = session.Id,
            Name = defaultTitle,
            Notes = "",
            CreatedUtc = session.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            StoppedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            DurationSeconds = Math.Round(session.ElapsedSeconds, 2),
            AppVersion = ver ?? "",
            AppBuild = buildCode,
            DeviceModel = $"{Build.Manufacturer} {Build.Model}".Trim(),
            AndroidRelease = Build.VERSION.Release ?? "",
            SdkInt = (int)Build.VERSION.SdkInt,
            StoppedByCap = stoppedByCap,
            CapReason = capReason,
            FlacCompressed = flacCompressed,
            AudioOutputFile = audioOutFile ?? "",
            AudioInputFile = audioInFile ?? "",
            VoiceNarrationFile = voiceNarrationFile ?? "",
            VoiceNarrationStartOffsetSeconds = voiceNarrationStartOffsetSeconds,
            VoiceNarrationDevice = voiceNarrationDevice ?? "",
            VoiceNarrationStatus = voiceNarrationStatus ?? "",
            EventCount = session.EventCount,
            DroppedEventCount = session.DroppedEventCount,
            BookmarkCount = session.BookmarkCount,
            LogLineCount = session.LogLineCount,
            ErrorCount = session.ErrorCount,
            WarnCount = session.WarnCount,
            JankCount = session.JankCount,
            FrozenCount = session.FrozenCount,
            GlitchWindows = audio?.TotalGlitchWindows ?? 0,
            DropoutEvents = audio?.TotalDropoutEvents ?? 0,
            NanInfSamples = audio?.TotalNanInfSamples ?? 0L,
            ClipSamples = audio?.TotalClipSamples ?? 0L,
            AudioOverruns = (audio?.OutputRingOverruns ?? 0L) + (audio?.InputRingOverruns ?? 0L),
            IntegratedLufs = audio != null && float.IsFinite(audio.IntegratedLufs) ? (float)Math.Round(audio.IntegratedLufs, 2) : -120f,
            MaxTruePeakDbtp = audio != null && float.IsFinite(audio.MaxTruePeakDbtp) ? (float)Math.Round(audio.MaxTruePeakDbtp, 2) : -120f,
            AudioSampleRate = audio?.OutputSampleRate ?? 0,
            AudioDurationSeconds = audio?.OutputDurationSeconds ?? 0.0,
            TotalBytes = totalBytes,
            Files = files
        };

        string manifestPath = Path.Combine(session.BundleDir, "manifest.json");
        WriteManifestAtomic(manifestPath, manifest);
        try {
            manifest.TotalBytes = totalBytes + new FileInfo(manifestPath).Length;
        } catch {
            // Keep estimate
        }
        return manifest;
    }

    static void WriteManifestAtomic(string manifestPath, FlightRecordingManifest manifest) {
        string json = JsonSerializer.Serialize(manifest, JsonPretty);
        string tmp = manifestPath + ".tmp";
        try {
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, manifestPath, overwrite: true);
        } catch {
            try {
                if (File.Exists(tmp)) {
                    File.Delete(tmp);
                }
            } catch {
                // Ignore partial manifest temp cleanup error
            }
            throw;
        }
    }

    static string ReadBoundedUtf8(string path, int maxChars) {
        if (maxChars <= 0) {
            return "";
        }
        FileInfo fi = new(path);
        if (fi.Length <= maxChars) {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        byte[] buf = new byte[maxChars];
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(-maxChars, SeekOrigin.End);
        int read = fs.Read(buf, 0, maxChars);
        string raw = Encoding.UTF8.GetString(buf, 0, read);
        int nl = raw.IndexOf('\n');
        string aligned = nl >= 0 && nl + 1 < raw.Length ? raw[(nl + 1)..] : raw;
        return $"[TRUNCATED: newest {read / 1024} KB of {fi.Length / 1024} KB]\n{aligned}";
    }

    static void NotifyStateChanged(FlightRecorderState state, string recordingId) {
        try {
            StateChanged?.Invoke(state, recordingId ?? "");
        } catch {
            // Never disrupt recorder transitions
        }
    }

    sealed class TimelineEvent {
        public long ElapsedMs { get; init; }
        public string Utc { get; init; } = "";
        public string Kind { get; init; } = "";
        public string Tag { get; init; } = "";
        public string Message { get; init; } = "";
        public string DataJson { get; init; }
    }

    sealed class ActiveSession {
        readonly ConcurrentQueue<TimelineEvent> eventQueue = new();
        readonly ConcurrentQueue<string> logQueue = new();
        readonly ManualResetEventSlim wakeEvent = new(false);
        readonly Stopwatch stopwatch = Stopwatch.StartNew();

        StreamWriter timelineWriter;
        StreamWriter appLogWriter;
        Thread writerThread;

        int queuedEvents;
        int queuedLogs;
        int stopFlag;

        int eventCount;
        int droppedEventCount;
        int bookmarkCount;
        int logLineCount;
        int errorCount;
        int warnCount;
        int jankCount;
        int frozenCount;
        long textBytesWritten;
        long extraBytesReserved;

        public Context AppContext { get; }
        public string Id { get; }
        public string BundleDir { get; }
        public DateTime CreatedUtc { get; }
        public FlightRecorderStartOptions Options { get; }
        public double MaxDurationSeconds { get; }
        public long MaxTotalBytes { get; }
        public DiagnosticAudioTapWriter AudioTap { get; set; }
        public PhoneMicNarrationCapture VoiceCapture { get; set; }
        public bool StoppedByCap { get; private set; }
        public string CapReason { get; private set; } = "";

        public double ElapsedSeconds => stopwatch.Elapsed.TotalSeconds;
        public int EventCount => Volatile.Read(ref eventCount);
        public int DroppedEventCount => Volatile.Read(ref droppedEventCount);
        public int BookmarkCount => Volatile.Read(ref bookmarkCount);
        public int LogLineCount => Volatile.Read(ref logLineCount);
        public int ErrorCount => Volatile.Read(ref errorCount);
        public int WarnCount => Volatile.Read(ref warnCount);
        public int JankCount => Volatile.Read(ref jankCount);
        public int FrozenCount => Volatile.Read(ref frozenCount);
        public long EstimatedTextBytes => Volatile.Read(ref textBytesWritten) + Volatile.Read(ref extraBytesReserved);

        public ActiveSession(
            Context appContext,
            string id,
            string bundleDir,
            DateTime createdUtc,
            FlightRecorderStartOptions options,
            double maxDurationSeconds,
            long maxTotalBytes) {
            AppContext = appContext;
            Id = id;
            BundleDir = bundleDir;
            CreatedUtc = createdUtc;
            Options = options;
            MaxDurationSeconds = maxDurationSeconds;
            MaxTotalBytes = maxTotalBytes;
        }

        public void StartBackgroundWriter() {
            timelineWriter = new StreamWriter(
                new FileStream(Path.Combine(BundleDir, "timeline.jsonl"), FileMode.Create, FileAccess.Write, FileShare.Read, 16384),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            appLogWriter = new StreamWriter(
                new FileStream(Path.Combine(BundleDir, "applogger_slice.txt"), FileMode.Create, FileAccess.Write, FileShare.Read, 16384),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            writerThread = new Thread(WriterLoop) {
                Name = "CavernizeFlightRecBg",
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.BelowNormal
            };
            writerThread.Start();
        }

        public void MarkAutoStopped(string reason) {
            StoppedByCap = true;
            if (string.IsNullOrEmpty(CapReason)) {
                CapReason = reason ?? "cap_reached";
            }
        }

        public bool TryReserveExtraBytes(long bytes) {
            if (bytes <= 0) {
                return true;
            }
            long audioBytes = AudioTap != null ? AudioTap.TotalAudioBytesWritten : 0L;
            if (EstimatedTextBytes + audioBytes + bytes > MaxTotalBytes) {
                return false;
            }
            Interlocked.Add(ref extraBytesReserved, bytes);
            return true;
        }

        public int IncrementBookmarkCount() => Interlocked.Increment(ref bookmarkCount);

        public void EnqueueEvent(string kind, string tag, string message, string dataJson) {
            if (Volatile.Read(ref stopFlag) != 0) {
                return;
            }
            EnqueueEventUnchecked(kind, tag, message, dataJson);
        }

        public void EnqueueEventUnchecked(string kind, string tag, string message, string dataJson) {
            if (Interlocked.Increment(ref queuedEvents) > MaxQueuedEvents) {
                Interlocked.Decrement(ref queuedEvents);
                Interlocked.Increment(ref droppedEventCount);
                return;
            }
            eventQueue.Enqueue(new TimelineEvent {
                ElapsedMs = stopwatch.ElapsedMilliseconds,
                Utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Kind = kind ?? "evt",
                Tag = tag ?? "APP",
                Message = message ?? "",
                DataJson = dataJson
            });
            Interlocked.Increment(ref eventCount);
        }

        public void EnqueueLogLine(string level, string category, string safeMessage, string formattedLine) {
            if (Volatile.Read(ref stopFlag) != 0 || string.IsNullOrEmpty(formattedLine)) {
                return;
            }
            if (string.Equals(level, "ERROR", StringComparison.Ordinal) ||
                string.Equals(level, "FATAL", StringComparison.Ordinal)) {
                Interlocked.Increment(ref errorCount);
                EnqueueEvent("log_error", category ?? "APP", $"{level}: {safeMessage}", null);
            } else if (string.Equals(level, "WARN", StringComparison.Ordinal)) {
                Interlocked.Increment(ref warnCount);
                EnqueueEvent("log_warn", category ?? "APP", safeMessage, null);
            }

            if (Interlocked.Increment(ref queuedLogs) > MaxQueuedLogLines) {
                Interlocked.Decrement(ref queuedLogs);
                Interlocked.Increment(ref droppedEventCount);
                return;
            }
            logQueue.Enqueue(formattedLine);
            Interlocked.Increment(ref logLineCount);
        }

        public void RecordJankFrame(
            double totalMs,
            double cpuMs,
            bool missedDeadline,
            int droppedCount,
            bool isFrozen,
            float refreshRateHz) {
            if (Volatile.Read(ref stopFlag) != 0) {
                return;
            }
            Interlocked.Increment(ref jankCount);
            if (isFrozen) {
                Interlocked.Increment(ref frozenCount);
            }
            string data = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"totalMs\":{totalMs:0.00},\"cpuMs\":{cpuMs:0.00},\"missedDeadline\":{(missedDeadline ? "true" : "false")},\"dropped\":{droppedCount},\"frozen\":{(isFrozen ? "true" : "false")},\"hz\":{refreshRateHz:0.0}}}");
            EnqueueEvent(
                isFrozen ? "frame_frozen" : "frame_jank",
                "UI",
                string.Create(CultureInfo.InvariantCulture, $"Frame {totalMs:0.0}ms (cpu={cpuMs:0.0}ms, dropped={droppedCount})"),
                data);
        }

        public void StopAndDrainTextWriters() {
            Volatile.Write(ref stopFlag, 1);
            try {
                wakeEvent.Set();
            } catch {
                // Ignore
            }
            if (writerThread != null && writerThread.IsAlive && writerThread != Thread.CurrentThread) {
                writerThread.Join(3000);
            }
            CloseWriters();
        }

        public void AbortAndDispose() {
            Volatile.Write(ref stopFlag, 1);
            try {
                VoiceCapture?.Dispose();
            } catch {
                // Ignore
            }
            try {
                wakeEvent.Set();
            } catch {
                // Ignore
            }
            CloseWriters();
        }

        void WriterLoop() {
            try {
                AndroidRuntimeTelemetry.ApplyBackgroundThreadQoS();
            } catch {
                // Best-effort QoS
            }
            try {
                while (Volatile.Read(ref stopFlag) == 0) {
                    DrainQueues();
                    if (stopwatch.Elapsed.TotalSeconds >= MaxDurationSeconds) {
                        OnSessionCapReached(this, "max_duration_sec");
                        break;
                    }
                    long totalBytes = EstimatedTextBytes + (AudioTap != null ? AudioTap.TotalAudioBytesWritten : 0L);
                    if (totalBytes >= MaxTotalBytes) {
                        OnSessionCapReached(this, "max_bytes");
                        break;
                    }
                    wakeEvent.Wait(BackgroundDrainCadenceMs);
                    wakeEvent.Reset();
                }
                DrainQueues();
            } catch (IOException ex) {
                Volatile.Write(ref stopFlag, 1);
                AppLogger.Warn("RECORDER", $"FlightRecorder text writer I/O error: {ex.Message}");
                OnSessionCapReached(this, "enospc");
            } catch {
                // Keep partial logs intact
            } finally {
                CloseWriters();
            }
        }

        void DrainQueues() {
            while (eventQueue.TryDequeue(out TimelineEvent ev)) {
                Interlocked.Decrement(ref queuedEvents);
                if (timelineWriter == null) {
                    continue;
                }
                string safeMsg = DiagnosticRecorderSecurity.SanitizeText(ev.Message);
                string safeData = string.IsNullOrEmpty(ev.DataJson) ? null : DiagnosticRecorderSecurity.SanitizeText(ev.DataJson);
                string line = FormatTimelineJsonLine(ev, safeMsg, safeData);
                long bytes = Encoding.UTF8.GetByteCount(line) + 1L;
                long total = EstimatedTextBytes + (AudioTap != null ? AudioTap.TotalAudioBytesWritten : 0L) + bytes;
                if (total <= MaxTotalBytes) {
                    timelineWriter.WriteLine(line);
                    Interlocked.Add(ref textBytesWritten, bytes);
                }
            }

            while (logQueue.TryDequeue(out string logLine)) {
                Interlocked.Decrement(ref queuedLogs);
                if (appLogWriter == null) {
                    continue;
                }
                string safeLine = DiagnosticRecorderSecurity.SanitizeText(logLine);
                long bytes = Encoding.UTF8.GetByteCount(safeLine);
                long total = EstimatedTextBytes + (AudioTap != null ? AudioTap.TotalAudioBytesWritten : 0L) + bytes;
                if (total <= MaxTotalBytes) {
                    appLogWriter.Write(safeLine);
                    Interlocked.Add(ref textBytesWritten, bytes);
                }
            }
        }

        static string FormatTimelineJsonLine(TimelineEvent ev, string safeMsg, string safeData) {
            string kindJson = JsonSerializer.Serialize(ev.Kind ?? "evt");
            string tagJson = JsonSerializer.Serialize(ev.Tag ?? "APP");
            string msgJson = JsonSerializer.Serialize(safeMsg ?? "");
            string utcJson = JsonSerializer.Serialize(ev.Utc ?? "");
            if (!string.IsNullOrEmpty(safeData) &&
                safeData.Length >= 2 &&
                safeData[0] == '{' &&
                safeData[^1] == '}') {
                return $"{{\"tMs\":{ev.ElapsedMs},\"utc\":{utcJson},\"kind\":{kindJson},\"tag\":{tagJson},\"msg\":{msgJson},\"data\":{safeData}}}";
            }
            return $"{{\"tMs\":{ev.ElapsedMs},\"utc\":{utcJson},\"kind\":{kindJson},\"tag\":{tagJson},\"msg\":{msgJson}}}";
        }

        void CloseWriters() {
            if (timelineWriter != null) {
                try {
                    timelineWriter.Flush();
                    timelineWriter.Dispose();
                } catch {
                    // Ignore
                }
                timelineWriter = null;
            }
            if (appLogWriter != null) {
                try {
                    appLogWriter.Flush();
                    appLogWriter.Dispose();
                } catch {
                    // Ignore
                }
                appLogWriter = null;
            }
            try {
                wakeEvent.Dispose();
            } catch {
                // Ignore
            }
        }
    }

    readonly record struct VoiceCaptureSummary(
        string WavPath,
        double StartOffsetSeconds,
        string DeviceLabel,
        string Status);

    sealed class PhoneMicNarrationCapture : IDisposable {
        const int SampleRate = 16000;
        const int Channels = 1;
        const int WavHeaderBytes = 44;

        readonly ActiveSession session;
        readonly object recLock = new();
        readonly object finalizeLock = new();

        Thread captureThread;
        AudioRecord activeRec;
        int stopFlag;
        int activeFlag;
        int finalized;
        bool loopFinished;
        bool captureAbandoned;

        public bool IsActive => Volatile.Read(ref activeFlag) != 0;
        public string WavPath { get; private set; } = "";
        public double StartOffsetSeconds { get; private set; }
        public string DeviceLabel { get; private set; } = "";
        public string Status { get; private set; } = "";

        public PhoneMicNarrationCapture(ActiveSession session) {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
        }

        public void Start() {
            if (session.AppContext.CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Permission.Granted) {
                Status = "permission_denied";
                session.EnqueueEventUnchecked("warn", "RECORDER_VOICE", "Voice narration skipped: RECORD_AUDIO permission not granted.", null);
                return;
            }
            captureThread = new Thread(CaptureLoop) {
                Name = "CavernizeFlightRecVoice",
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.BelowNormal
            };
            captureThread.Start();
        }

        public VoiceCaptureSummary StopAndFinalize() {
            if (Interlocked.Exchange(ref finalized, 1) != 0) {
                lock (finalizeLock) {
                    return new VoiceCaptureSummary(WavPath, StartOffsetSeconds, DeviceLabel, Status);
                }
            }
            Volatile.Write(ref stopFlag, 1);
            lock (recLock) {
                if (activeRec != null) {
                    try {
                        activeRec.Stop();
                    } catch {
                        // Ignore stop error while unblocking read
                    }
                }
            }
            if (captureThread != null && captureThread.IsAlive && captureThread != Thread.CurrentThread) {
                captureThread.Join(3500);
            }
            lock (finalizeLock) {
                if (captureThread != null && !loopFinished) {
                    captureAbandoned = true;
                    WavPath = "";
                    Status = "finalize_timeout";
                }
                return new VoiceCaptureSummary(WavPath, StartOffsetSeconds, DeviceLabel, Status);
            }
        }

        void CaptureLoop() {
            try {
                AndroidRuntimeTelemetry.ApplyBackgroundThreadQoS();
            } catch {
                // Best-effort QoS
            }

            AudioDeviceInfo builtinMic = null;
            string resolvedLabel = "BuiltinMic";
            try {
                if (session.AppContext.GetSystemService(Context.AudioService) is AudioManager am) {
                    AudioDeviceInfo[] inputs = am.GetDevices(GetDevicesTargets.Inputs);
                    if (inputs != null) {
                        for (int i = 0; i < inputs.Length; i++) {
                            AudioDeviceInfo dev = inputs[i];
                            if (dev != null && dev.Type == AudioDeviceType.BuiltinMic) {
                                builtinMic = dev;
                                string prod = dev.ProductName?.ToString()?.Trim();
                                if (!string.IsNullOrEmpty(prod)) {
                                    resolvedLabel = prod;
                                }
                                break;
                            }
                        }
                    }
                }
            } catch {
                // Best-effort input device lookup
            }
            DeviceLabel = resolvedLabel;

            AudioRecord rec = null;
            FileStream wavStream = null;
            string tempWavPath = Path.Combine(session.BundleDir, "narration_mic.wav");
            long wavDataBytes = 0L;
            bool gotFirstRead = false;

            try {
                int minBuf = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Mono, AudioEncoding.Pcm16bit);
                if (minBuf <= 0) {
                    Status = "mic_busy_fallback";
                    session.EnqueueEventUnchecked("warn", "RECORDER_VOICE", "Voice narration fallback: AudioRecord min buffer unavailable.", null);
                    return;
                }
                int bufBytes = Math.Max(minBuf * 2, 16000);
                rec = new AudioRecord(AudioSource.VoiceRecognition, SampleRate, ChannelIn.Mono, AudioEncoding.Pcm16bit, bufBytes);
                if (rec.State != Android.Media.State.Initialized) {
                    DisposeAudioRecordSafely(rec);
                    rec = null;
                    Status = "mic_busy_fallback";
                    session.EnqueueEventUnchecked("warn", "RECORDER_VOICE", "Voice narration fallback: AudioRecord failed to initialize (mic busy).", null);
                    return;
                }
                if (builtinMic != null && OperatingSystem.IsAndroidVersionAtLeast(28)) {
                    try {
                        rec.SetPreferredDevice(builtinMic);
                    } catch {
                        // Continue with default VoiceRecognition route
                    }
                }
                if (Volatile.Read(ref stopFlag) != 0) {
                    DisposeAudioRecordSafely(rec);
                    rec = null;
                    Status = "empty";
                    return;
                }

                rec.StartRecording();
                if (rec.RecordingState != RecordState.Recording) {
                    DisposeAudioRecordSafely(rec);
                    rec = null;
                    Status = "mic_busy_fallback";
                    session.EnqueueEventUnchecked("warn", "RECORDER_VOICE", "Voice narration fallback: AudioRecord did not enter Recording state.", null);
                    return;
                }

                lock (recLock) {
                    activeRec = rec;
                }

                if (!session.TryReserveExtraBytes(WavHeaderBytes)) {
                    Status = "cap_reached";
                    OnSessionCapReached(session, "max_bytes");
                    return;
                }

                wavStream = new FileStream(tempWavPath, FileMode.Create, FileAccess.Write, FileShare.Read, 8192);
                WriteMonoWavHeaderPlaceholder(wavStream);
                Volatile.Write(ref activeFlag, 1);

                short[] pcmBuf = new short[1024];
                byte[] byteBuf = new byte[1024 * sizeof(short)];
                while (Volatile.Read(ref stopFlag) == 0) {
                    int read = rec.Read(pcmBuf, 0, pcmBuf.Length);
                    if (read < 0) {
                        break;
                    }
                    if (read == 0) {
                        Thread.Sleep(10);
                        continue;
                    }
                    if (!gotFirstRead) {
                        gotFirstRead = true;
                        StartOffsetSeconds = Math.Round(session.ElapsedSeconds, 3);
                    }
                    int byteCount = read * sizeof(short);
                    if (!session.TryReserveExtraBytes(byteCount)) {
                        OnSessionCapReached(session, "max_bytes");
                        break;
                    }
                    for (int i = 0; i < read; i++) {
                        BinaryPrimitives.WriteInt16LittleEndian(byteBuf.AsSpan(i * 2, 2), pcmBuf[i]);
                    }
                    wavStream.Write(byteBuf, 0, byteCount);
                    wavDataBytes += byteCount;
                }
            } catch (IOException ex) {
                AppLogger.Warn("RECORDER", $"PhoneMicNarrationCapture I/O error: {ex.Message}");
                _ = AndroidFileHelper.IsDiskFullException(ex);
                OnSessionCapReached(session, "enospc");
            } catch (Exception ex) {
                if (Volatile.Read(ref stopFlag) == 0 && !gotFirstRead) {
                    Status = "mic_busy_fallback";
                    session.EnqueueEventUnchecked("warn", "RECORDER_VOICE", $"Voice narration fallback: {ex.Message}", null);
                } else {
                    AppLogger.Warn("RECORDER", $"PhoneMicNarrationCapture loop error: {ex.Message}");
                }
            } finally {
                Volatile.Write(ref activeFlag, 0);
                lock (recLock) {
                    DisposeAudioRecordSafely(activeRec ?? rec);
                    activeRec = null;
                    rec = null;
                }
                lock (finalizeLock) {
                    PatchAndCloseMonoWav(ref wavStream, wavDataBytes);
                    if (captureAbandoned) {
                        try {
                            if (File.Exists(tempWavPath)) {
                                File.Delete(tempWavPath);
                            }
                        } catch {
                            // Ignore timed-out temp WAV cleanup failure
                        }
                        WavPath = "";
                        Status = "finalize_timeout";
                    } else if (wavDataBytes > 0 && File.Exists(tempWavPath) && new FileInfo(tempWavPath).Length > WavHeaderBytes) {
                        WavPath = tempWavPath;
                        if (string.IsNullOrEmpty(Status)) {
                            Status = "captured_wav";
                        }
                    } else {
                        try {
                            if (File.Exists(tempWavPath) && new FileInfo(tempWavPath).Length <= WavHeaderBytes) {
                                File.Delete(tempWavPath);
                            }
                        } catch {
                            // Ignore empty temp WAV cleanup failure
                        }
                        if (string.IsNullOrEmpty(Status)) {
                            Status = "empty";
                        }
                    }
                    loopFinished = true;
                }
            }
        }

        static void WriteMonoWavHeaderPlaceholder(Stream fs) {
            Span<byte> hdr = stackalloc byte[WavHeaderBytes];
            hdr[0] = (byte)'R';
            hdr[1] = (byte)'I';
            hdr[2] = (byte)'F';
            hdr[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), 36u);
            hdr[8] = (byte)'W';
            hdr[9] = (byte)'A';
            hdr[10] = (byte)'V';
            hdr[11] = (byte)'E';
            hdr[12] = (byte)'f';
            hdr[13] = (byte)'m';
            hdr[14] = (byte)'t';
            hdr[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(20, 2), 1); // PCM
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(22, 2), Channels);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(24, 4), SampleRate);
            uint byteRate = SampleRate * Channels * sizeof(short);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(28, 4), byteRate);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(32, 2), Channels * sizeof(short));
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(34, 2), 16);
            hdr[36] = (byte)'d';
            hdr[37] = (byte)'a';
            hdr[38] = (byte)'t';
            hdr[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(40, 4), 0u);
            fs.Write(hdr);
        }

        static void PatchAndCloseMonoWav(ref FileStream fs, long dataBytes) {
            if (fs == null) {
                return;
            }
            try {
                uint safeData = (uint)Math.Clamp(dataBytes, 0L, uint.MaxValue - 36u);
                Span<byte> u32 = stackalloc byte[4];
                fs.Flush();
                fs.Seek(4, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(u32, safeData + 36u);
                fs.Write(u32);
                fs.Seek(40, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(u32, safeData);
                fs.Write(u32);
                fs.Flush();
            } catch {
                // Keep written bytes readable
            } finally {
                try {
                    fs.Dispose();
                } catch {
                    // Ignore
                }
                fs = null;
            }
        }

        static void DisposeAudioRecordSafely(AudioRecord rec) {
            if (rec == null) {
                return;
            }
            try { rec.Stop(); } catch { }
            try { rec.Release(); } catch { }
            try { rec.Dispose(); } catch { }
        }

        public void Dispose() {
            StopAndFinalize();
        }
    }
}
