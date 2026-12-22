#nullable enable

using System.Text.Json;

using Android.Content;

using Cavernize.Logic.Library;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.State;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Library;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Headless <see cref="ILiveBridgeAppHost"/> backed by <see cref="PlaybackStateManager"/>,
/// <see cref="AppStateStore"/>, <see cref="SqliteLibraryIndexStore"/>, and <see cref="AndroidRuntimeTelemetry"/>
/// so Live Bridge v3 continues operating when <see cref="MainActivity"/> is closed or detached.
/// </summary>
public sealed class HeadlessPlaybackBridgeHost : ILiveBridgeAppHost {
    static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    readonly PlaybackStateManager stateManager;
    readonly Context appContext;

    public HeadlessPlaybackBridgeHost(PlaybackStateManager stateManager) {
        this.stateManager = stateManager ?? throw new ArgumentNullException(nameof(stateManager));
        appContext = stateManager.AppContext;
    }

    AppSettingsStore ResolveSettingsStore() =>
        stateManager.SettingsStore ?? new AppSettingsStore(appContext);

    public Task<string> GetAppStateJsonAsync() {
        AppStateSnapshot snap = stateManager.StateStore.Current;
        RealtimePlayerEngine? eng = stateManager.Engine;
        return Task.FromResult(JsonSerializer.Serialize(new {
            uiHostAttached = false,
            mode = "headless_playback_service",
            stateEpoch = snap.Epoch.Value,
            hasActiveSession = snap.Playback.HasActiveSession,
            isPlaying = eng?.IsPlaying ?? snap.Playback.IsPlaying,
            isLiveMonitoringOrCalibrating = eng?.IsLiveMonitoringOrCalibrating ?? false,
            currentSeconds = Math.Round(eng?.CurrentSeconds ?? snap.Playback.PositionSeconds, 2),
            totalSeconds = Math.Round(eng?.TotalSeconds ?? snap.Playback.DurationSeconds, 2),
            loop = eng?.Loop ?? false,
            activeTrackUri = snap.Playback.ActiveTrackUri ?? "",
            activeTrackTitle = snap.Playback.ActiveTrackTitle ?? "",
            audioRoute = snap.Playback.AudioRoute,
            sampleRate = snap.Playback.SampleRate,
            libraryTrackCount = snap.Library.TotalTracks,
            standbyWakeRunning = LiveBridgeWakeService.IsRunning
        }, PrettyJson));
    }

    public Task<string> GetDspTelemetryJsonAsync() {
        RealtimePlayerEngine? eng = stateManager.Engine;
        AppSettingsStore store = ResolveSettingsStore();
        System.Numerics.Vector3 rot = eng?.ListenerRotation ?? default;
        System.Numerics.Vector3 pos = eng?.ListenerPosition ?? default;
        return Task.FromResult(JsonSerializer.Serialize(new {
            uiHostAttached = false,
            headphoneVirtualizer = eng?.HeadphoneVirtualizer ?? store.HeadphoneVirtualizer,
            environmentType = eng?.EnvironmentType.ToString() ?? "",
            audioQuality = eng?.AudioQuality.ToString() ?? "",
            distanceSimulation = eng?.DistanceSimulation ?? false,
            hybrid714BuildCount = eng?.Hybrid714BuildCount ?? 0,
            listenerRotation = new { pitch = Math.Round(rot.X, 2), yaw = Math.Round(rot.Y, 2), roll = Math.Round(rot.Z, 2) },
            listenerPosition = new { x = Math.Round(pos.X, 2), y = Math.Round(pos.Y, 2), z = Math.Round(pos.Z, 2) },
            iso226Enabled = store.Iso226Enabled,
            lgsrEnabled = store.LgsrEnabled,
            loudnessNormMode = store.LoudnessNormModeIndex,
            headTrackingEnabled = store.HeadTrackingEnabled,
            headTrackingAvailable = stateManager.HeadTracker != null,
            proAudioBridgeAvailable = NativeProAudioBridge.IsAvailable,
            duckGain = stateManager.AudioOutput?.DuckGain ?? 1.0f,
            audioXRuns = AndroidRuntimeTelemetry.BuildAudioXRunObject(stateManager.AudioOutput),
            frameMetrics = AndroidRuntimeTelemetry.BuildFrameMetricsObject(),
            thermalStatus = AndroidRuntimeTelemetry.GetThermalStatusCode(appContext)
        }, PrettyJson));
    }

    public async Task<string> QueryLibraryJsonAsync(string query, int limit, bool musicOnly = false) {
        int clampedLimit = Math.Clamp(limit, 1, 100);
        SqliteLibraryIndexStore indexStore = SqliteLibraryIndexStore.GetShared(appContext);
        IReadOnlyList<LibraryTrackRecord> records = await indexStore.QueryTracksAsync(
            searchText: string.IsNullOrWhiteSpace(query) ? null : query,
            isVideo: musicOnly ? false : null,
            limit: clampedLimit,
            offset: 0).ConfigureAwait(false);

        var tracks = records.Select(t => new {
            t.Title,
            Artist = t.Artist ?? "",
            Album = t.Album ?? "",
            DurationMs = (long)Math.Round(Math.Max(0.0, t.DurationSeconds) * 1000.0),
            FormatBadge = t.Codec,
            IsSpatial = t.HasAtmos || t.Channels > 2,
            ChannelCount = t.Channels,
            FilePath = t.Uri
        }).ToList();

        return JsonSerializer.Serialize(new {
            uiHostAttached = false,
            source = "sqlite_library_index",
            totalTracks = stateManager.StateStore.Current.Library.TotalTracks,
            returned = tracks.Count,
            musicOnly,
            query = query ?? "",
            tracks
        }, PrettyJson);
    }

    public Task<string> DumpUiTreeJsonAsync(int maxDepth, bool includeGeometry = true) =>
        Task.FromResult(JsonSerializer.Serialize(new {
            ok = false,
            uiHostAttached = false,
            error = "ui_host_detached"
        }, PrettyJson));

    public Task<string> CaptureUiScreenshotJsonAsync(int maxWidth, int quality) =>
        Task.FromResult(JsonSerializer.Serialize(new {
            ok = false,
            uiHostAttached = false,
            error = "ui_host_detached"
        }, PrettyJson));

    public Task<(bool ok, string message)> SwitchTabAsync(int tabIndex, string tabName) =>
        Task.FromResult((false, "ui_host_detached: tab_switch requires MainActivity."));

    public Task<(bool ok, string message)> PlaybackControlAsync(string action, double? value) {
        string act = (action ?? "").Trim().ToLowerInvariant();
        (bool ok, string msg) result = act switch {
            "play" => stateManager.PlayFromBridge(),
            "pause" => stateManager.PauseFromBridge(),
            "toggle" => stateManager.TogglePlayPauseFromBridge(),
            "stop" => stateManager.StopFromBridge(),
            "seek" => value.HasValue
                ? stateManager.SeekFromBridge(value.Value)
                : (false, "seek requires {value: seconds}."),
            "seek_rel" => stateManager.SeekRelativeFromBridge(value ?? 10.0),
            "loop" => stateManager.ToggleLoopFromBridge(),
            "next" or "prev" or "previous" => (false, "ui_host_detached: queue skip requires MainActivity."),
            _ => (false, $"Unknown playback action '{act}'.")
        };
        return Task.FromResult(result);
    }

    public Task<(bool ok, string message)> OpenFileAsync(string path, bool autoPlay, int? switchToTab) =>
        Task.FromResult((false, "ui_host_detached: open_file requires MainActivity."));

    public Task<(bool ok, string message)> ExecuteUiActionAsync(string action, string message) {
        string act = (action ?? "").Trim().ToLowerInvariant();
        if (act == "reset_head_pose") {
            if (stateManager.HeadTracker == null) {
                return Task.FromResult((false, "Head tracker is not attached."));
            }
            stateManager.HeadTracker.Recenter();
            return Task.FromResult((true, "Recentered head-tracking forward reference."));
        }
        return Task.FromResult((false, $"ui_host_detached: UI action '{action}' requires MainActivity."));
    }

    public Task<(bool ok, string message)> ClickUiElementAsync(string textQuery, int index) =>
        Task.FromResult((false, "ui_host_detached: ui_click requires MainActivity."));

    public Task<(bool ok, string json)> UiInteractAsync(JsonElement argsEl) =>
        Task.FromResult((false, JsonSerializer.Serialize(new {
            ok = false,
            uiHostAttached = false,
            error = "ui_host_detached"
        })));

    public Task<(bool ok, string output)> ExecuteOnUiThreadReflectAsync(Func<(bool ok, string output)> fn) {
        if (fn == null) {
            return Task.FromResult((false, "ui_host_detached"));
        }
        try {
            return Task.FromResult(fn());
        } catch (Exception ex) {
            return Task.FromResult((false, $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    public object? GetReflectionRoot(string rootName) {
        return (rootName ?? "").Trim().ToLowerInvariant() switch {
            "store" or "settings" => ResolveSettingsStore(),
            "player" or "engine" => stateManager.Engine,
            "audiodevice" or "device" => stateManager.DeviceProfiles,
            "headtracking" or "head" => stateManager.HeadTracker,
            "proaudio" or "usb" => stateManager.UsbManager,
            "playback" or "statemanager" => stateManager,
            "output" or "audiooutput" => stateManager.AudioOutput,
            _ => null
        };
    }

    public Task<(List<SelfCheckItem> Checks, List<UiPerfSample> PerfSamples)> RunLiveUiSelfAuditAsync(
        Action<string> onProgress,
        CancellationToken ct) =>
        Task.FromResult((new List<SelfCheckItem>(), new List<UiPerfSample>()));

    public Task ApplySettingsChangedAsync() {
        AppSettingsStore store = ResolveSettingsStore();
        ProAudioMicSource micSrc = (ProAudioMicSource)Math.Clamp(store.ProAudioMicSource, 0, 2);
        AudioDeviceProfileManager? devProfiles = stateManager.DeviceProfiles;
        if (devProfiles != null && devProfiles.PreferredMicSource != micSrc) {
            devProfiles.PreferredMicSource = micSrc;
        }
        stateManager.UsbManager?.UpdateMicSource(micSrc);

        RealtimePlayerEngine? eng = stateManager.Engine;
        if (eng != null) {
            if (eng.HeadphoneVirtualizer != store.HeadphoneVirtualizer) {
                eng.HeadphoneVirtualizer = store.HeadphoneVirtualizer;
            }
            eng.ApplyLoudnessConfig(store.BuildLoudnessConfig());
            eng.ApplyTransauralXtcConfig(store.BuildTransauralXtcConfig());
        }

        AndroidAudioOutput? output = stateManager.AudioOutput;
        if (output != null) {
            if (output.LowLatencyMode != store.LowLatencyAudio) {
                output.LowLatencyMode = store.LowLatencyAudio;
            }
            if (output.UsbDacNativeSampleRate != store.UsbDacNativeSampleRate) {
                output.UsbDacNativeSampleRate = store.UsbDacNativeSampleRate;
            }
            output.ApplyProAudioConfig(store.BuildProAudioConfig());
        }
        return Task.CompletedTask;
    }

    public Task<string> GetRuntimeTelemetryJsonAsync() =>
        Task.FromResult(AndroidRuntimeTelemetry.BuildRuntimeTelemetryJson(appContext, stateManager.AudioOutput));

    public Task<string> GetSoakSnapshotJsonAsync(bool forceGc = false) =>
        Task.FromResult(AndroidRuntimeTelemetry.BuildSoakSnapshotJson(appContext, forceGc: forceGc));

    public Task<string> GetMutualExclusionSnapshotJsonAsync() {
        AppSettingsStore store = ResolveSettingsStore();
        RealtimePlayerEngine? eng = stateManager.Engine;
        AudioDeviceRouteInfo? route = stateManager.DeviceProfiles?.CurrentDevice;
        bool isSpeaker = route?.IsSpeakerHardware ?? false;
        bool xtcEnabled = store.TransauralXtcEnabled;
        bool xtcActive = eng?.TransauralXtcDiagnostics.IsActive ?? false;
        bool xtcAutoBypassHp = store.TransauralXtcAutoBypassHeadphones;
        bool sceneBrir = eng?.SceneHub?.IsMeasuredBrirActive ?? false;
        bool ismEnabled = eng?.ExternalizationConfig.IsmRoomEnabled ?? store.IsmRoomEnabled;
        bool qaBlock = MvsepCloudClient.IsQaCloudBlockActive || store.IsQaMvsepBlockActive;

        List<string> violations = [];
        if (isSpeaker && ismEnabled) {
            violations.Add("speaker_ambience_not_bypassed");
        }
        if (isSpeaker && sceneBrir) {
            violations.Add("speaker_brir_not_bypassed");
        }
        if (!isSpeaker && xtcActive && xtcAutoBypassHp) {
            violations.Add("xtc_active_on_headphones");
        }

        return Task.FromResult(JsonSerializer.Serialize(new {
            uiHostAttached = false,
            isPlaying = eng?.IsPlaying ?? false,
            isSpeakerRoute = isSpeaker,
            isHeadphoneRoute = !isSpeaker,
            headphoneVirtualizer = store.HeadphoneVirtualizer,
            engineHeadphoneVirtualizer = eng?.HeadphoneVirtualizer ?? false,
            transauralXtcEnabled = xtcEnabled,
            transauralXtcActive = xtcActive,
            transauralXtcAutoBypassHeadphones = xtcAutoBypassHp,
            storeIsmRoomEnabled = store.IsmRoomEnabled,
            arbitratedIsmRoomEnabled = ismEnabled,
            sceneHubMeasuredBrirActive = sceneBrir,
            qaMvsepBlockActive = qaBlock,
            invariantViolations = violations
        }, PrettyJson));
    }
}
