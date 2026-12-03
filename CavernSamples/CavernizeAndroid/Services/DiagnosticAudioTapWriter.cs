using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using Cavern.Filters;
using Cavern.ProAudio;

namespace CavernizeAndroid.Services;

/// <summary>
/// Pure-.NET redaction, bundle-name sanitization, and confined-path traversal guards shared by
/// <see cref="DiagnosticAudioTapWriter"/>, <see cref="DiagnosticFlightRecorderService"/>, and offline unit tests.
/// </summary>
public static class DiagnosticRecorderSecurity {
    static readonly Regex SensitiveValueRegex = new(
        @"(?:\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9_]{20,}\b|" +
        @"\bgithub_pat_[A-Za-z0-9_]{20,}\b|" +
        @"(?i)\bAuthorization\s*:\s*(?:Bearer|Basic|token)\s+[^\s""',;\}]+|" +
        @"(?i)\bBearer\s+[A-Za-z0-9._\-+/=]{12,}|" +
        @"(?i)(""(?:[a-z0-9_-]*(?:api[_-]?key|access[_-]?token|refresh[_-]?token|pat|token|password|passwd|pwd|secret|authorization|credential))""\s*:\s*"")[^""]*""|" +
        @"(?i)((?:[a-z0-9_-]*(?:api[_-]?key|access[_-]?token|refresh[_-]?token|pat|token|password|passwd|pwd|secret|credential))\s*[=:]\s*)[^\s&""';,\}]+)",
        RegexOptions.Compiled);

    static readonly Regex SafeIdRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{2,79}$", RegexOptions.Compiled);

    /// <summary>Redacts GitHub PATs, Bearer tokens, JSON secret fields, and key=value credentials.</summary>
    public static string SanitizeText(string text) {
        if (string.IsNullOrEmpty(text)) {
            return "";
        }
        return SensitiveValueRegex.Replace(text, match => {
            if (match.Groups[1].Success && !string.IsNullOrEmpty(match.Groups[1].Value)) {
                return match.Groups[1].Value + "[REDACTED]\"";
            }
            if (match.Groups[2].Success && !string.IsNullOrEmpty(match.Groups[2].Value)) {
                return match.Groups[2].Value + "[REDACTED]";
            }
            string v = match.Value;
            if (v.StartsWith("Authorization", StringComparison.OrdinalIgnoreCase)) {
                return "Authorization: [REDACTED]";
            }
            if (v.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase)) {
                return "Bearer [REDACTED]";
            }
            return "[REDACTED_TOKEN]";
        });
    }

    /// <summary>Sanitizes a user-supplied bug recording title into a safe single-line display string.</summary>
    public static string SanitizeRecordingTitle(string rawTitle, string fallbackTitle = "Bug Recording") {
        string cleaned = SanitizeText(rawTitle ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cleaned.Length > 120) {
            cleaned = cleaned[..120].Trim();
        }
        return string.IsNullOrWhiteSpace(cleaned) ? fallbackTitle : cleaned;
    }

    /// <summary>Validates that a bundle ID contains only safe filename characters without path separators.</summary>
    public static bool IsValidRecordingId(string recordingId) {
        if (string.IsNullOrWhiteSpace(recordingId)) {
            return false;
        }
        if (recordingId.Contains("..", StringComparison.Ordinal) ||
            recordingId.Contains('/', StringComparison.Ordinal) ||
            recordingId.Contains('\\', StringComparison.Ordinal) ||
            recordingId.Contains('\0', StringComparison.Ordinal)) {
            return false;
        }
        return SafeIdRegex.IsMatch(recordingId);
    }

    /// <summary>
    /// Confines a relative bundle ID (and optional single relative child filename) strictly inside
    /// <paramref name="rootDirectory"/>, rejecting any path traversal escape or symlink-like prefix mismatch.
    /// </summary>
    public static bool TryResolveSafeBundlePath(
        string rootDirectory,
        string recordingId,
        string relativeFileName,
        out string fullPath) {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(rootDirectory) || !IsValidRecordingId(recordingId)) {
            return false;
        }
        try {
            string canonicalRoot = Path.GetFullPath(rootDirectory);
            string rootPrefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? canonicalRoot
                : canonicalRoot + Path.DirectorySeparatorChar;
            string bundleDir = Path.GetFullPath(Path.Combine(canonicalRoot, recordingId));
            if (!bundleDir.StartsWith(rootPrefix, StringComparison.Ordinal)) {
                return false;
            }
            if (string.IsNullOrEmpty(relativeFileName)) {
                fullPath = bundleDir;
                return true;
            }
            if (relativeFileName.Contains("..", StringComparison.Ordinal) ||
                relativeFileName.Contains('/', StringComparison.Ordinal) ||
                relativeFileName.Contains('\\', StringComparison.Ordinal) ||
                relativeFileName.Contains(':', StringComparison.Ordinal) ||
                relativeFileName.Contains('\0', StringComparison.Ordinal) ||
                Path.IsPathRooted(relativeFileName)) {
                return false;
            }
            string bundlePrefix = bundleDir.EndsWith(Path.DirectorySeparatorChar)
                ? bundleDir
                : bundleDir + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(bundleDir, relativeFileName));
            if (!candidate.StartsWith(bundlePrefix, StringComparison.Ordinal)) {
                return false;
            }
            fullPath = candidate;
            return true;
        } catch {
            return false;
        }
    }
}

/// <summary>Configuration for <see cref="DiagnosticAudioTapWriter"/>.</summary>
public sealed class DiagnosticAudioTapConfig {
    /// <summary>Default maximum recording duration in seconds (180 s = 3 minutes).</summary>
    public const double DefaultMaxDurationSeconds = 180.0;

    /// <summary>Default maximum total bundle size in bytes (60 MiB = 62,914,560 bytes).</summary>
    public const long DefaultMaxTotalBytes = 60L * 1024L * 1024L;

    /// <summary>Exact power-of-two stereo frame capacity holding 512 KB of interleaved float32 audio (65,535 frames).</summary>
    public const int DefaultRingCapacityFrames = 65535;

    /// <summary>Target directory where <c>audio_output.wav</c>, optional <c>audio_input.wav</c>, and <c>output_metrics.jsonl</c> are written.</summary>
    public string BundleDirectory { get; init; } = "";

    /// <summary>Default sample rate used until the first audio block arrives.</summary>
    public int InitialSampleRate { get; init; } = 48000;

    /// <summary>When true, allocates a secondary 512 KB SPSC ring to tap active full-duplex microphone input.</summary>
    public bool IncludeDuplexInput { get; init; }

    /// <summary>Hard recording duration ceiling in seconds (clamped to [1; 180]).</summary>
    public double MaxDurationSeconds { get; init; } = DefaultMaxDurationSeconds;

    /// <summary>Hard total bundle disk byte ceiling (clamped to [65536; 62914560]).</summary>
    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;

    /// <summary>Background drainer polling cadence in milliseconds (default 40 ms).</summary>
    public int DrainCadenceMs { get; init; } = 40;

    /// <summary>Optional callback to lower background thread OS priority (e.g. Android <c>ThreadPriority.Background</c>).</summary>
    public Action ApplyBackgroundThreadQoS { get; init; }

    /// <summary>Optional provider returning external bundle bytes written by text/timeline writers for strict total-cap accounting.</summary>
    public Func<long> ExternalBundleBytesProvider { get; init; }

    /// <summary>Optional callback invoked on the background thread when the duration or byte cap auto-stops capture.</summary>
    public Action<string> OnCapReached { get; init; }

    /// <summary>Optional callback invoked on the background thread when a disk write I/O error (e.g. ENOSPC) stops capture.</summary>
    public Action<string> OnWriteError { get; init; }
}

/// <summary>Immutable forensic summary produced when <see cref="DiagnosticAudioTapWriter"/> finalizes.</summary>
public sealed class DiagnosticAudioTapSummary {
    public bool OutputCaptured { get; init; }
    public string OutputWavPath { get; init; } = "";
    public int OutputSampleRate { get; init; }
    public int Channels { get; init; } = 2;
    public long TotalOutputFrames { get; init; }
    public double OutputDurationSeconds { get; init; }
    public long OutputWavBytes { get; init; }
    public long OutputRingOverruns { get; init; }
    public int SampleRateChangeCount { get; init; }

    public bool InputCaptured { get; init; }
    public string InputWavPath { get; init; } = "";
    public int InputSampleRate { get; init; }
    public long TotalInputFrames { get; init; }
    public double InputDurationSeconds { get; init; }
    public long InputWavBytes { get; init; }
    public long InputRingOverruns { get; init; }

    public string MetricsJsonlPath { get; init; } = "";
    public long MetricsBytes { get; init; }
    public int MetricsWindowCount { get; init; }

    public float IntegratedLufs { get; init; } = float.NaN;
    public float MaxTruePeakDbtp { get; init; } = -120f;
    public float MaxSamplePeakDbfs { get; init; } = -120f;
    public long TotalClipSamples { get; init; }
    public long TotalNanInfSamples { get; init; }
    public int TotalDropoutEvents { get; init; }
    public int TotalGlitchWindows { get; init; }

    public bool StoppedByCap { get; init; }
    public string CapReason { get; init; } = "";
}

/// <summary>
/// Zero-GC, lock-free Single-Producer Single-Consumer (SPSC) audio flight-recorder tap.
/// Captures post-DSP rendered stereo float32 output (and optional active duplex input) via
/// <see cref="LockFreeAudioRingBuffer"/> with zero heap allocations and zero locks on the RT audio thread,
/// draining on a background thread to PCM16 stereo WAV and per-100ms ITU-R BS.1770-5 / peak / dropout / NaN
/// forensic telemetry (<c>output_metrics.jsonl</c>) under strict 180 s / 60 MB safety ceilings.
/// </summary>
public sealed class DiagnosticAudioTapWriter : IDisposable {
    const int DrainChunkFrames = 2048;
    const int WavHeaderBytes = 44;
    const int StereoChannels = 2;
    const int BytesPerPcm16StereoFrame = StereoChannels * sizeof(short);
    const float ActiveSignalThreshold = 1e-4f;
    const float DigitalZeroThreshold = 1e-6f;
    const float ClipLinearThreshold = 0.9995f;
    const double MinDropoutDurationSeconds = 0.004; // 4 ms continuous digital zero after active signal

    readonly DiagnosticAudioTapConfig config;
    readonly Action<string> onWriteError;
    readonly double maxDurationSec;
    readonly long maxTotalBytes;
    readonly int drainCadenceMs;

    readonly LockFreeAudioRingBuffer outputRing;
    readonly LockFreeAudioRingBuffer inputRing;

    // Pre-allocated background-thread drain scratch buffers (zero RT impact)
    readonly float[] drainOutFloat = new float[DrainChunkFrames * StereoChannels];
    readonly byte[] drainOutPcmBytes = new byte[DrainChunkFrames * BytesPerPcm16StereoFrame];
    readonly float[] drainInFloat;
    readonly byte[] drainInPcmBytes;

    readonly ManualResetEventSlim wakeEvent = new(false);
    readonly Stopwatch sessionStopwatch = new();
    readonly object finalizeLock = new();

    Thread drainerThread;
    int armed;
    int inputArmed;
    int stopRequested;
    int finalized;

    int observedOutputSampleRate;
    int observedInputSampleRate;
    int lockedOutputSampleRate;
    int lockedInputSampleRate;
    int sampleRateChangeCount;

    FileStream outputWavStream;
    FileStream inputWavStream;
    StreamWriter metricsWriter;
    string outputWavPath = "";
    string inputWavPath = "";
    string metricsPath = "";

    LoudnessMeter loudnessMeter;
    long totalOutputFrames;
    long totalInputFrames;
    long outputWavDataBytes;
    long inputWavDataBytes;
    long metricsBytesWritten;
    int metricsWindowCount;

    // Continuous signal / glitch state across chunks and 100ms windows
    int windowTargetFrames = 4800;
    int dropoutThresholdFrames = 192;
    int winFrames;
    float winPeakL;
    float winPeakR;
    double winSqSumL;
    double winSqSumR;
    int winClips;
    int winNanInf;
    int winDropouts;
    int winMaxZeroRunFrames;
    float winMaxStep;
    long lastReportedOverruns;

    bool hasSeenActiveSignal;
    int consecutiveZeroFrames;
    bool dropoutCountedForCurrentRun;
    bool hasPrevSample;
    float prevL;
    float prevR;

    float totalPeakLinear;
    long totalClipSamples;
    long totalNanInfSamples;
    int totalDropoutEvents;
    int totalGlitchWindows;

    bool stoppedByCap;
    string capReason = "";
    DiagnosticAudioTapSummary cachedSummary;

    /// <summary>True while the RT producer output tap is armed.</summary>
    public bool IsArmed => Volatile.Read(ref armed) != 0;

    /// <summary>True while the RT producer duplex input tap is armed.</summary>
    public bool IsInputArmed => Volatile.Read(ref inputArmed) != 0;

    /// <summary>Total post-DSP stereo frames written to <c>audio_output.wav</c> so far.</summary>
    public long TotalOutputFramesWritten => Volatile.Read(ref totalOutputFrames);

    /// <summary>Total SPSC output ring overruns observed while armed.</summary>
    public long OutputOverrunCount => outputRing.OverrunCount;

    /// <summary>Total SPSC input ring overruns observed while armed.</summary>
    public long InputOverrunCount => inputRing != null ? inputRing.OverrunCount : 0L;

    /// <summary>Total glitches (100ms windows with NaN/Inf, dropout, or ring overrun) observed so far.</summary>
    public int TotalGlitchWindows => Volatile.Read(ref totalGlitchWindows);

    /// <summary>Total audio + metrics bytes written by this tap so far.</summary>
    public long TotalAudioBytesWritten =>
        (Volatile.Read(ref outputWavDataBytes) > 0 ? Volatile.Read(ref outputWavDataBytes) + WavHeaderBytes : 0L) +
        (Volatile.Read(ref inputWavDataBytes) > 0 ? Volatile.Read(ref inputWavDataBytes) + WavHeaderBytes : 0L) +
        Volatile.Read(ref metricsBytesWritten);

    /// <summary>Creates a new lock-free diagnostic audio tap targeting <paramref name="config"/>.</summary>
    public DiagnosticAudioTapWriter(DiagnosticAudioTapConfig config, Action<string> onWriteError = null) {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.onWriteError = onWriteError ?? config.OnWriteError;
        if (string.IsNullOrWhiteSpace(config.BundleDirectory)) {
            throw new ArgumentException("BundleDirectory is required.", nameof(config));
        }

        maxDurationSec = Math.Clamp(
            double.IsFinite(config.MaxDurationSeconds) && config.MaxDurationSeconds > 0.0
                ? config.MaxDurationSeconds
                : DiagnosticAudioTapConfig.DefaultMaxDurationSeconds,
            1.0,
            DiagnosticAudioTapConfig.DefaultMaxDurationSeconds);
        maxTotalBytes = Math.Clamp(
            config.MaxTotalBytes > 0L ? config.MaxTotalBytes : DiagnosticAudioTapConfig.DefaultMaxTotalBytes,
            65536L,
            DiagnosticAudioTapConfig.DefaultMaxTotalBytes);
        drainCadenceMs = Math.Clamp(config.DrainCadenceMs > 0 ? config.DrainCadenceMs : 40, 10, 200);

        int initSr = Math.Clamp(config.InitialSampleRate >= 8000 ? config.InitialSampleRate : 48000, 8000, 192000);
        observedOutputSampleRate = initSr;
        observedInputSampleRate = initSr;

        outputRing = new LockFreeAudioRingBuffer(DiagnosticAudioTapConfig.DefaultRingCapacityFrames, StereoChannels);
        if (config.IncludeDuplexInput) {
            inputRing = new LockFreeAudioRingBuffer(DiagnosticAudioTapConfig.DefaultRingCapacityFrames, StereoChannels);
            drainInFloat = new float[DrainChunkFrames * StereoChannels];
            drainInPcmBytes = new byte[DrainChunkFrames * BytesPerPcm16StereoFrame];
        }
    }

    /// <summary>Arms the lock-free SPSC rings and starts the background WAV/metrics drainer thread.</summary>
    public void Start() {
        lock (finalizeLock) {
            if (drainerThread != null || Volatile.Read(ref finalized) != 0) {
                return;
            }
            Directory.CreateDirectory(config.BundleDirectory);
            metricsPath = Path.Combine(config.BundleDirectory, "output_metrics.jsonl");
            metricsWriter = new StreamWriter(
                new FileStream(metricsPath, FileMode.Create, FileAccess.Write, FileShare.Read, 16384),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            sessionStopwatch.Restart();
            Volatile.Write(ref stopRequested, 0);
            Volatile.Write(ref armed, 1);
            if (inputRing != null) {
                Volatile.Write(ref inputArmed, 1);
            }

            drainerThread = new Thread(BackgroundDrainLoop) {
                Name = "CavernizeAudioTapBg",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            drainerThread.Start();
        }
    }

    /// <summary>
    /// Zero-GC, lock-free RT producer hook for post-DSP stereo interleaved output frames.
    /// Safe to invoke directly from Path B (<c>libusb</c>), Path A (<c>AAudio</c>), or <c>AudioTrack</c> loops.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TryTapOutputFrames(float[] interleavedStereo, int frameOffset, int frameCount, int sampleRate) {
        if (Volatile.Read(ref armed) == 0 || interleavedStereo == null || frameCount <= 0 || frameOffset < 0) {
            return 0;
        }
        if (sampleRate >= 8000 && sampleRate <= 192000) {
            int prev = Volatile.Read(ref observedOutputSampleRate);
            if (prev != sampleRate) {
                Volatile.Write(ref observedOutputSampleRate, sampleRate);
                int locked = Volatile.Read(ref lockedOutputSampleRate);
                if (locked > 0 && locked != sampleRate) {
                    Interlocked.Increment(ref sampleRateChangeCount);
                }
            }
        }
        return outputRing.Write(interleavedStereo, frameOffset * StereoChannels, frameCount);
    }

    /// <summary>
    /// Zero-GC, lock-free RT producer hook for active full-duplex stereo interleaved microphone capture frames.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TryTapInputFrames(float[] interleavedStereo, int frameOffset, int frameCount, int sampleRate) {
        if (Volatile.Read(ref inputArmed) == 0 || inputRing == null || interleavedStereo == null || frameCount <= 0 || frameOffset < 0) {
            return 0;
        }
        if (sampleRate >= 8000 && sampleRate <= 192000) {
            Volatile.Write(ref observedInputSampleRate, sampleRate);
        }
        return inputRing.Write(interleavedStereo, frameOffset * StereoChannels, frameCount);
    }

    /// <summary>Immediately disarms the RT producer hooks without waiting for background disk drain.</summary>
    public void Disarm() {
        Volatile.Write(ref armed, 0);
        Volatile.Write(ref inputArmed, 0);
    }

    /// <summary>
    /// Disarms RT taps, drains all remaining ring frames, flushes final metrics, patches WAV headers,
    /// and returns the immutable <see cref="DiagnosticAudioTapSummary"/>. Idempotent.
    /// </summary>
    public DiagnosticAudioTapSummary StopAndFinalize() {
        Disarm();
        Volatile.Write(ref stopRequested, 1);
        try {
            wakeEvent.Set();
        } catch {
            // Ignore if already disposed
        }

        Thread toJoin;
        lock (finalizeLock) {
            toJoin = drainerThread;
        }
        if (toJoin != null && toJoin.IsAlive && toJoin != Thread.CurrentThread) {
            toJoin.Join(4000);
        }

        lock (finalizeLock) {
            if (cachedSummary == null) {
                FinalizeStreamsLocked();
                cachedSummary = BuildSummaryLocked();
            }
            Volatile.Write(ref finalized, 1);
            return cachedSummary;
        }
    }

    void BackgroundDrainLoop() {
        try {
            config.ApplyBackgroundThreadQoS?.Invoke();
        } catch {
            // Best-effort QoS
        }

        try {
            while (Volatile.Read(ref stopRequested) == 0) {
                bool didWork = DrainAvailableFrames(allowCapTrigger: true);
                if (Volatile.Read(ref stopRequested) != 0) {
                    break;
                }
                if (CheckDurationCap()) {
                    break;
                }
                if (!didWork) {
                    wakeEvent.Wait(drainCadenceMs);
                    wakeEvent.Reset();
                }
            }

            // Final drain of remaining buffered frames (respecting byte cap so ceiling is never breached)
            DrainAvailableFrames(allowCapTrigger: false);
        } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
            Disarm();
            Volatile.Write(ref stopRequested, 1);
            if (!stoppedByCap) {
                stoppedByCap = true;
                capReason = ex is IOException ? "enospc" : "write_error";
            }
            try {
                onWriteError?.Invoke(ex.Message);
            } catch {
                // Never disrupt finalization
            }
        } catch {
            // Preserve partial WAV & metrics cleanly in finally
        } finally {
            lock (finalizeLock) {
                if (cachedSummary == null) {
                    FinalizeStreamsLocked();
                    cachedSummary = BuildSummaryLocked();
                }
                Volatile.Write(ref finalized, 1);
            }
        }
    }

    bool CheckDurationCap() {
        int sr = lockedOutputSampleRate >= 8000 ? lockedOutputSampleRate : Math.Max(8000, Volatile.Read(ref observedOutputSampleRate));
        double audioSec = totalOutputFrames / (double)sr;
        double wallSec = sessionStopwatch.Elapsed.TotalSeconds;
        if (audioSec >= maxDurationSec || wallSec >= maxDurationSec) {
            TriggerCapStop("max_duration_sec");
            return true;
        }
        if (ComputeCombinedBundleBytes() >= maxTotalBytes) {
            TriggerCapStop("max_bytes");
            return true;
        }
        return false;
    }

    void TriggerCapStop(string reason) {
        if (stoppedByCap) {
            return;
        }
        stoppedByCap = true;
        capReason = reason ?? "cap_reached";
        Disarm();
        Volatile.Write(ref stopRequested, 1);
        try {
            config.OnCapReached?.Invoke(capReason);
        } catch {
            // Never disrupt finalization
        }
    }

    long ComputeCombinedBundleBytes() {
        long ext = 0L;
        try {
            if (config.ExternalBundleBytesProvider != null) {
                ext = Math.Max(0L, config.ExternalBundleBytesProvider());
            }
        } catch {
            ext = 0L;
        }
        return TotalAudioBytesWritten + ext;
    }

    bool DrainAvailableFrames(bool allowCapTrigger) {
        bool didWork = false;

        // Drain output ring
        while (true) {
            int avail = outputRing.AvailableFramesToRead;
            if (avail <= 0) {
                break;
            }
            int toRead = Math.Min(avail, DrainChunkFrames);
            int read = outputRing.Read(drainOutFloat, 0, toRead, zeroFillMissing: false);
            if (read <= 0) {
                break;
            }
            didWork = true;
            if (!ProcessAndWriteOutputChunk(read, allowCapTrigger)) {
                return didWork;
            }
        }

        // Drain optional active duplex input ring
        if (inputRing != null) {
            while (true) {
                int avail = inputRing.AvailableFramesToRead;
                if (avail <= 0) {
                    break;
                }
                int toRead = Math.Min(avail, DrainChunkFrames);
                int read = inputRing.Read(drainInFloat, 0, toRead, zeroFillMissing: false);
                if (read <= 0) {
                    break;
                }
                didWork = true;
                if (!ProcessAndWriteInputChunk(read, allowCapTrigger)) {
                    return didWork;
                }
            }
        }

        return didWork;
    }

    bool ProcessAndWriteOutputChunk(int frameCount, bool allowCapTrigger) {
        EnsureOutputStreamInitialized();

        // Reserve safety margin for metrics line + WAV headers so total bundle bytes NEVER exceed maxTotalBytes
        long usedBytes = ComputeCombinedBundleBytes();
        long remainingBytes = maxTotalBytes - usedBytes;
        int allowedFrames = (int)Math.Min(frameCount, Math.Max(0L, remainingBytes / BytesPerPcm16StereoFrame));
        if (allowedFrames <= 0) {
            if (allowCapTrigger) {
                TriggerCapStop("max_bytes");
            }
            return false;
        }

        int sr = lockedOutputSampleRate;
        int remainingDurFrames = (int)Math.Clamp(
            (long)Math.Ceiling(maxDurationSec * sr) - totalOutputFrames,
            0L,
            int.MaxValue);
        if (allowedFrames > remainingDurFrames) {
            allowedFrames = remainingDurFrames;
        }
        if (allowedFrames <= 0) {
            if (allowCapTrigger) {
                TriggerCapStop("max_duration_sec");
            }
            return false;
        }

        int offsetFrame = 0;
        while (offsetFrame < allowedFrames) {
            int spaceInWindow = Math.Max(1, windowTargetFrames - winFrames);
            int sliceFrames = Math.Min(allowedFrames - offsetFrame, spaceInWindow);
            AnalyzeAndConvertSlice(offsetFrame, sliceFrames);
            offsetFrame += sliceFrames;

            if (winFrames >= windowTargetFrames) {
                EmitMetricsWindow(isFinalPartial: false);
            }
        }

        bool hitCap = allowedFrames < frameCount;
        if (hitCap && allowCapTrigger) {
            string reason = (totalOutputFrames >= (long)Math.Ceiling(maxDurationSec * sr))
                ? "max_duration_sec"
                : "max_bytes";
            TriggerCapStop(reason);
            return false;
        }
        return true;
    }

    void EnsureOutputStreamInitialized() {
        if (outputWavStream != null) {
            return;
        }
        int sr = Math.Clamp(Volatile.Read(ref observedOutputSampleRate), 8000, 192000);
        Volatile.Write(ref lockedOutputSampleRate, sr);
        windowTargetFrames = Math.Max(1, sr / 10); // Exact 100 ms windows
        dropoutThresholdFrames = Math.Max(16, (int)Math.Round(sr * MinDropoutDurationSeconds));
        loudnessMeter = new LoudnessMeter(sr, StereoChannels);

        outputWavPath = Path.Combine(config.BundleDirectory, "audio_output.wav");
        outputWavStream = new FileStream(outputWavPath, FileMode.Create, FileAccess.Write, FileShare.Read, 32768);
        WriteWavHeaderPlaceholder(outputWavStream, sr, StereoChannels);
    }

    void AnalyzeAndConvertSlice(int startFrame, int frameCount) {
        int byteOff = 0;
        for (int f = 0; f < frameCount; f++) {
            int sampleIdx = (startFrame + f) * StereoChannels;
            float l = drainOutFloat[sampleIdx];
            float r = drainOutFloat[sampleIdx + 1];

            if (!float.IsFinite(l)) {
                winNanInf++;
                totalNanInfSamples++;
                l = 0f;
                drainOutFloat[sampleIdx] = 0f;
            }
            if (!float.IsFinite(r)) {
                winNanInf++;
                totalNanInfSamples++;
                r = 0f;
                drainOutFloat[sampleIdx + 1] = 0f;
            }

            float absL = MathF.Abs(l);
            float absR = MathF.Abs(r);
            if (absL > winPeakL) winPeakL = absL;
            if (absR > winPeakR) winPeakR = absR;
            float frameMax = absL > absR ? absL : absR;
            if (frameMax > totalPeakLinear) totalPeakLinear = frameMax;

            winSqSumL += (double)l * l;
            winSqSumR += (double)r * r;

            if (absL >= ClipLinearThreshold || absR >= ClipLinearThreshold) {
                winClips++;
                totalClipSamples++;
            }

            if (hasPrevSample) {
                float step = MathF.Max(MathF.Abs(l - prevL), MathF.Abs(r - prevR));
                if (step > winMaxStep) {
                    winMaxStep = step;
                }
            }
            prevL = l;
            prevR = r;
            hasPrevSample = true;

            if (absL > ActiveSignalThreshold || absR > ActiveSignalThreshold) {
                hasSeenActiveSignal = true;
                consecutiveZeroFrames = 0;
                dropoutCountedForCurrentRun = false;
            } else if (absL <= DigitalZeroThreshold && absR <= DigitalZeroThreshold && hasSeenActiveSignal) {
                consecutiveZeroFrames++;
                if (consecutiveZeroFrames > winMaxZeroRunFrames) {
                    winMaxZeroRunFrames = consecutiveZeroFrames;
                }
                if (!dropoutCountedForCurrentRun && consecutiveZeroFrames >= dropoutThresholdFrames) {
                    dropoutCountedForCurrentRun = true;
                    winDropouts++;
                    totalDropoutEvents++;
                }
            } else {
                consecutiveZeroFrames = 0;
                dropoutCountedForCurrentRun = false;
            }

            short pcmL = FloatToPcm16(l);
            short pcmR = FloatToPcm16(r);
            BinaryPrimitives.WriteInt16LittleEndian(drainOutPcmBytes.AsSpan(byteOff, 2), pcmL);
            BinaryPrimitives.WriteInt16LittleEndian(drainOutPcmBytes.AsSpan(byteOff + 2, 2), pcmR);
            byteOff += BytesPerPcm16StereoFrame;
        }

        loudnessMeter.AnalyzeInterleaved(drainOutFloat, startFrame * StereoChannels, frameCount, StereoChannels);
        outputWavStream.Write(drainOutPcmBytes, 0, byteOff);
        Interlocked.Add(ref outputWavDataBytes, byteOff);
        Interlocked.Add(ref totalOutputFrames, frameCount);
        winFrames += frameCount;
    }

    void EmitMetricsWindow(bool isFinalPartial) {
        if (metricsWriter == null || winFrames <= 0) {
            return;
        }
        int sr = lockedOutputSampleRate >= 8000 ? lockedOutputSampleRate : 48000;
        long audioMs = (long)Math.Round(totalOutputFrames * 1000.0 / sr);
        long wallMs = sessionStopwatch.ElapsedMilliseconds;

        float rmsL = LinearToDbfs((float)Math.Sqrt(winSqSumL / winFrames));
        float rmsR = LinearToDbfs((float)Math.Sqrt(winSqSumR / winFrames));
        float peakL = LinearToDbfs(winPeakL);
        float peakR = LinearToDbfs(winPeakR);
        LoudnessAnalysisSnapshot ls = loudnessMeter != null ? loudnessMeter.Snapshot : LoudnessAnalysisSnapshot.Empty();

        long curOverruns = outputRing.OverrunCount;
        long overrunDelta = Math.Max(0L, curOverruns - lastReportedOverruns);
        lastReportedOverruns = curOverruns;

        double zeroRunMs = Math.Round(winMaxZeroRunFrames * 1000.0 / sr, 2);
        bool glitch = winNanInf > 0 || winDropouts > 0 || overrunDelta > 0;
        if (glitch) {
            Interlocked.Increment(ref totalGlitchWindows);
        }

        string lufsMStr = float.IsFinite(ls.MomentaryLufs)
            ? ls.MomentaryLufs.ToString("0.00", CultureInfo.InvariantCulture)
            : "null";
        string lufsSStr = float.IsFinite(ls.ShortTermLufs)
            ? ls.ShortTermLufs.ToString("0.00", CultureInfo.InvariantCulture)
            : "null";

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"tMs\":{wallMs},\"audioMs\":{audioMs},\"sr\":{sr},\"frames\":{winFrames},\"lufsM\":{lufsMStr},\"lufsS\":{lufsSStr},\"rmsL\":{rmsL:0.00},\"rmsR\":{rmsR:0.00},\"peakL\":{peakL:0.00},\"peakR\":{peakR:0.00},\"truePeakDbtp\":{ls.TruePeakDbtp:0.00},\"clip\":{winClips},\"nanInf\":{winNanInf},\"dropouts\":{winDropouts},\"zeroRunMs\":{zeroRunMs:0.00},\"maxStep\":{winMaxStep:0.000},\"overruns\":{overrunDelta},\"glitch\":{(glitch ? "true" : "false")},\"partial\":{(isFinalPartial ? "true" : "false")}}}");

        // Respect hard total byte cap for metrics file too
        long lineBytes = Encoding.UTF8.GetByteCount(line) + 1L;
        if (ComputeCombinedBundleBytes() + lineBytes <= maxTotalBytes) {
            metricsWriter.WriteLine(line);
            Interlocked.Add(ref metricsBytesWritten, lineBytes);
            metricsWindowCount++;
        }

        winFrames = 0;
        winPeakL = 0f;
        winPeakR = 0f;
        winSqSumL = 0.0;
        winSqSumR = 0.0;
        winClips = 0;
        winNanInf = 0;
        winDropouts = 0;
        winMaxZeroRunFrames = 0;
        winMaxStep = 0f;
    }

    bool ProcessAndWriteInputChunk(int frameCount, bool allowCapTrigger) {
        if (inputWavStream == null) {
            int sr = Math.Clamp(Volatile.Read(ref observedInputSampleRate), 8000, 192000);
            Volatile.Write(ref lockedInputSampleRate, sr);
            inputWavPath = Path.Combine(config.BundleDirectory, "audio_input.wav");
            inputWavStream = new FileStream(inputWavPath, FileMode.Create, FileAccess.Write, FileShare.Read, 16384);
            WriteWavHeaderPlaceholder(inputWavStream, sr, StereoChannels);
        }

        long remainingBytes = maxTotalBytes - ComputeCombinedBundleBytes();
        int allowedFrames = (int)Math.Min(frameCount, Math.Max(0L, remainingBytes / BytesPerPcm16StereoFrame));
        if (allowedFrames <= 0) {
            if (allowCapTrigger) {
                TriggerCapStop("max_bytes");
            }
            return false;
        }

        int byteOff = 0;
        for (int f = 0; f < allowedFrames; f++) {
            int sampleIdx = f * StereoChannels;
            float l = drainInFloat[sampleIdx];
            float r = drainInFloat[sampleIdx + 1];
            short pcmL = FloatToPcm16(float.IsFinite(l) ? l : 0f);
            short pcmR = FloatToPcm16(float.IsFinite(r) ? r : 0f);
            BinaryPrimitives.WriteInt16LittleEndian(drainInPcmBytes.AsSpan(byteOff, 2), pcmL);
            BinaryPrimitives.WriteInt16LittleEndian(drainInPcmBytes.AsSpan(byteOff + 2, 2), pcmR);
            byteOff += BytesPerPcm16StereoFrame;
        }

        inputWavStream.Write(drainInPcmBytes, 0, byteOff);
        Interlocked.Add(ref inputWavDataBytes, byteOff);
        Interlocked.Add(ref totalInputFrames, allowedFrames);

        if (allowedFrames < frameCount && allowCapTrigger) {
            TriggerCapStop("max_bytes");
            return false;
        }
        return true;
    }

    void FinalizeStreamsLocked() {
        try {
            if (winFrames > 0) {
                EmitMetricsWindow(isFinalPartial: true);
            }
        } catch {
            // Best-effort final partial window
        }

        if (metricsWriter != null) {
            try {
                metricsWriter.Flush();
                metricsWriter.Dispose();
            } catch {
                // Ignore
            }
            metricsWriter = null;
        }

        PatchAndCloseWav(ref outputWavStream, outputWavDataBytes);
        PatchAndCloseWav(ref inputWavStream, inputWavDataBytes);
    }

    DiagnosticAudioTapSummary BuildSummaryLocked() {
        LoudnessAnalysisSnapshot ls = loudnessMeter != null ? loudnessMeter.Snapshot : LoudnessAnalysisSnapshot.Empty();
        int outSr = lockedOutputSampleRate > 0 ? lockedOutputSampleRate : Volatile.Read(ref observedOutputSampleRate);
        int inSr = lockedInputSampleRate > 0 ? lockedInputSampleRate : Volatile.Read(ref observedInputSampleRate);
        long outBytes = outputWavDataBytes > 0 ? outputWavDataBytes + WavHeaderBytes : 0L;
        long inBytes = inputWavDataBytes > 0 ? inputWavDataBytes + WavHeaderBytes : 0L;

        return new DiagnosticAudioTapSummary {
            OutputCaptured = totalOutputFrames > 0 && !string.IsNullOrEmpty(outputWavPath) && File.Exists(outputWavPath),
            OutputWavPath = totalOutputFrames > 0 ? outputWavPath : "",
            OutputSampleRate = outSr,
            Channels = StereoChannels,
            TotalOutputFrames = totalOutputFrames,
            OutputDurationSeconds = outSr > 0 ? Math.Round(totalOutputFrames / (double)outSr, 3) : 0.0,
            OutputWavBytes = outBytes,
            OutputRingOverruns = outputRing.OverrunCount,
            SampleRateChangeCount = Volatile.Read(ref sampleRateChangeCount),

            InputCaptured = totalInputFrames > 0 && !string.IsNullOrEmpty(inputWavPath) && File.Exists(inputWavPath),
            InputWavPath = totalInputFrames > 0 ? inputWavPath : "",
            InputSampleRate = inSr,
            TotalInputFrames = totalInputFrames,
            InputDurationSeconds = inSr > 0 ? Math.Round(totalInputFrames / (double)inSr, 3) : 0.0,
            InputWavBytes = inBytes,
            InputRingOverruns = inputRing != null ? inputRing.OverrunCount : 0L,

            MetricsJsonlPath = !string.IsNullOrEmpty(metricsPath) && File.Exists(metricsPath) ? metricsPath : "",
            MetricsBytes = metricsBytesWritten,
            MetricsWindowCount = metricsWindowCount,

            IntegratedLufs = ls.IntegratedLufs,
            MaxTruePeakDbtp = ls.MaxTruePeakDbtp,
            MaxSamplePeakDbfs = LinearToDbfs(totalPeakLinear),
            TotalClipSamples = totalClipSamples,
            TotalNanInfSamples = totalNanInfSamples,
            TotalDropoutEvents = totalDropoutEvents,
            TotalGlitchWindows = Volatile.Read(ref totalGlitchWindows),

            StoppedByCap = stoppedByCap,
            CapReason = capReason
        };
    }

    static void WriteWavHeaderPlaceholder(FileStream fs, int sampleRate, int channels) {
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
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(22, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(24, 4), (uint)sampleRate);
        uint byteRate = (uint)(sampleRate * channels * sizeof(short));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(28, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(32, 2), (ushort)(channels * sizeof(short)));
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(34, 2), 16);
        hdr[36] = (byte)'d';
        hdr[37] = (byte)'a';
        hdr[38] = (byte)'t';
        hdr[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(40, 4), 0u);
        fs.Write(hdr);
    }

    static void PatchAndCloseWav(ref FileStream fs, long dataBytes) {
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static short FloatToPcm16(float sample) {
        float clamped = Math.Clamp(sample, -1f, 1f);
        int scaled = (int)MathF.Round(clamped * 32767f);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float LinearToDbfs(float linear) =>
        linear > 1e-6f ? 20f * MathF.Log10(linear) : -120f;

    public void Dispose() {
        StopAndFinalize();
        try {
            wakeEvent.Dispose();
        } catch {
            // Ignore
        }
    }
}
