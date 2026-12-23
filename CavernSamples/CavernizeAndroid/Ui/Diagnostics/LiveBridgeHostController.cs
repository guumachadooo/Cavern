using System.Text.Json;
using System.Text.Json.Serialization;

using Android.Views;

using CavernizeAndroid.Services;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Diagnostics;

/// <summary>
/// Live Bridge v3 host controller backing <see cref="ILiveBridgeAppHost"/> on <see cref="MainActivity"/>:
/// marshals UI-thread state snapshots, telemetry, reflection roots, and dispatches inspection,
/// automation, and live UI self-audits to sibling diagnostic controllers.
/// </summary>
public sealed class LiveBridgeHostController : ILiveBridgeAppHost {
    readonly MainUiContext ui;

    public LiveBridgeHostController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal static readonly JsonSerializerOptions BridgeJsonOpts = new() {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    static double SafeRound(double v, int digits = 2) => double.IsFinite(v) ? Math.Round(v, digits) : 0.0;

    static Task<T> DisposedTask<T>() =>
        Task.FromException<T>(new InvalidOperationException("MainActivity is destroyed or finishing."));

    LiveBridgeUiInspector Inspector => ui.Controllers.GetOrCreate(() => new LiveBridgeUiInspector(ui));
    LiveBridgeActionExecutor Actions => ui.Controllers.GetOrCreate(() => new LiveBridgeActionExecutor(ui));
    SelfAuditController SelfAudit => ui.Controllers.GetOrCreate(() => new SelfAuditController(ui));

    internal static Task<T> RunOnUiThreadWithTimeoutAsync<T>(MainUiContext ui, Func<T> action, int timeoutMs = 6000) {
        if (ui == null || !ui.IsUiAlive) {
            return DisposedTask<T>();
        }
        MainActivity host = ui.Host;
        TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try {
            host.RunOnUiThread(() => {
                if (!ui.IsUiAlive) {
                    tcs.TrySetException(new InvalidOperationException("MainActivity is destroyed or finishing."));
                    return;
                }
                try {
                    tcs.TrySetResult(action());
                } catch (Exception ex) {
                    tcs.TrySetException(ex);
                }
            });
        } catch (Exception ex) {
            tcs.TrySetException(ex);
        }
        return WaitWithTimeoutAsync(tcs.Task, timeoutMs);
    }

    internal static async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, int timeoutMs) {
        Task delay = Task.Delay(timeoutMs);
        Task completed = await Task.WhenAny(task, delay).ConfigureAwait(false);
        if (completed != task) {
            _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException($"UI host operation timed out after {timeoutMs}ms.");
        }
        return await task.ConfigureAwait(false);
    }

    public Task<string> GetAppStateJsonAsync() => RunOnUiThreadWithTimeoutAsync(ui, () => {
        MainActivity host = ui.Host;
        return JsonSerializer.Serialize(new {
            uiHostAttached = true,
            activeTab = ui.ShellState.activeTab,
            activeSettingsCategory = ui.Settings.HubNav.ActiveSettingsCategory,
            isSettingsProMode = ui.Settings.SearchPro.IsSettingsProMode,
            activeDialogCount = OneUiModalDialog.GetActiveDialogs().Count,
            isOperationRunning = ui.ShellState.isOperationRunning,
            isPreparingTrueHD = ui.ShellState.isPreparingTrueHD,
            loadedFile = host.LoadedFile?.Path ?? "",
            selectedTrack = ui.ShellState.selectedTrack?.ToString() ?? "",
            selectedCodec = ui.ShellState.selectedTrack?.Codec.ToString() ?? "",
            selectedSupported = ui.ShellState.selectedTrack?.Supported ?? false,
            isPlaying = ui.ShellState.playerEngine?.IsPlaying ?? false,
            currentSeconds = SafeRound(ui.ShellState.playerEngine?.CurrentSeconds ?? 0),
            totalSeconds = SafeRound(ui.ShellState.playerEngine?.TotalSeconds ?? 0),
            loop = ui.ShellState.playerEngine?.Loop ?? false,
            currentTitle = ui.ShellState.currentMediaMeta?.Title ?? "",
            currentArtist = ui.ShellState.currentMediaMeta?.Artist ?? "",
            headerStatus = ui.ShellState.currentHeaderStatusText ?? "",
            trackSummary = ui.ShellState.currentTrackSummaryText ?? "",
            libraryTrackCount = (ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot)?.Tracks?.Count ?? 0,
            standbyWakeRunning = LiveBridgeWakeService.IsRunning
        }, BridgeJsonOpts);
    });

    public Task<string> GetRuntimeTelemetryJsonAsync() =>
        Task.FromResult(AndroidRuntimeTelemetry.BuildRuntimeTelemetryJson(ui.Host, ui.ShellState.audioOutput));

    public async Task<string> GetSoakSnapshotJsonAsync(bool forceGc = false) {
        MainActivity host = ui.Host;
        (int views, int clickables, int dlgs, bool opRunning, int tab) = await RunOnUiThreadWithTimeoutAsync(ui, () => {
            (int total, int clickable) = CountInspectableViews();
            return (total, clickable, OneUiModalDialog.GetActiveDialogs().Count, ui.ShellState.isOperationRunning, ui.ShellState.activeTab);
        }, 5000).ConfigureAwait(false);
        return AndroidRuntimeTelemetry.BuildSoakSnapshotJson(
            host,
            forceGc: forceGc,
            viewCount: views,
            clickableViewCount: clickables,
            activeDialogs: dlgs,
            isOperationRunning: opRunning,
            activeTab: tab);
    }

    public Task<string> GetMutualExclusionSnapshotJsonAsync() => RunOnUiThreadWithTimeoutAsync(ui, () => {
        MainActivity host = ui.Host;
        bool isSpeaker = ui.Shell.SpatialCoord.IsActiveOutputSpeakerRoute();
        bool isAtmos = ui.Neural.PlayAi.IsActiveTrackMultichannelOrAtmos();
        bool xtcEnabled = ui.ShellState.store?.TransauralXtcEnabled ?? false;
        bool xtcActive = ui.ShellState.playerEngine?.TransauralXtcDiagnostics.IsActive ?? false;
        bool xtcAutoBypassHp = ui.ShellState.store?.TransauralXtcAutoBypassHeadphones ?? true;
        bool shouldBypassAmbience = ui.Shell.SpatialCoord.ShouldAutoBypassRoomAmbienceForSpeakers();
        bool storeIsm = ui.ShellState.store?.IsmRoomEnabled ?? false;
        bool arbitratedIsm = ui.Shell.SpatialCoord.BuildArbitratedExternalizationConfig().IsmRoomEnabled;
        bool sceneBrir = ui.ShellState.playerEngine?.SceneHub?.IsMeasuredBrirActive ?? false;
        bool hideChannelUpmix = ui.Shell.RoomSignal.ShouldHideChannelUpmixSelectors();
        Cavernize.Logic.Spatial.NeuralAudioConfig nCfg = ui.ShellState.store?.BuildNeuralAudioConfig();
        bool qaBlock = Cavernize.Logic.Spatial.MvsepCloudClient.IsQaCloudBlockActive || (ui.ShellState.store?.IsQaMvsepBlockActive ?? false);
        bool canUseCloud = ui.Neural.Mvsep.CanUseMvsepCloud(nCfg);
        long blockedReqs = Cavernize.Logic.Spatial.MvsepCloudClient.QaBlockedRequestCount;
        int backendIdx = ui.ShellState.store?.NeuralExecutionBackendIndex ?? 0;

        List<string> violations = [];
        if (isSpeaker && arbitratedIsm) {
            violations.Add("speaker_ambience_not_bypassed");
        }
        if (isSpeaker && sceneBrir) {
            violations.Add("speaker_brir_not_bypassed");
        }
        if (!isSpeaker && xtcActive && xtcAutoBypassHp) {
            violations.Add("xtc_active_on_headphones");
        }
        if (qaBlock && canUseCloud) {
            violations.Add("mvsep_cloud_unblocked_under_qa");
        }
        if (isAtmos && !hideChannelUpmix) {
            violations.Add("atmos_channel_upmix_not_hidden");
        }

        return JsonSerializer.Serialize(new {
            activeTab = ui.ShellState.activeTab,
            activeDialogCount = OneUiModalDialog.GetActiveDialogs().Count,
            isOperationRunning = ui.ShellState.isOperationRunning,
            isPreparingTrueHD = ui.ShellState.isPreparingTrueHD,
            isNeuralPrepRunning = ui.ShellState.isNeuralPrepRunning,
            loadedFile = host.LoadedFile?.Path ?? "",
            selectedCodec = ui.ShellState.selectedTrack?.Codec.ToString() ?? "",
            isTrackMultichannelOrAtmos = isAtmos,
            isPlaying = ui.ShellState.playerEngine?.IsPlaying ?? false,
            isSpeakerRoute = isSpeaker,
            isHeadphoneRoute = !isSpeaker,
            headphoneVirtualizer = ui.ShellState.store?.HeadphoneVirtualizer ?? false,
            engineHeadphoneVirtualizer = ui.ShellState.playerEngine?.HeadphoneVirtualizer ?? false,
            transauralXtcEnabled = xtcEnabled,
            transauralXtcActive = xtcActive,
            transauralXtcAutoBypassHeadphones = xtcAutoBypassHp,
            isSpeakerXtcOutputActive = ui.Shell.SpatialCoord.IsSpeakerXtcOutputActive(),
            shouldAutoBypassRoomAmbience = shouldBypassAmbience,
            storeIsmRoomEnabled = storeIsm,
            arbitratedIsmRoomEnabled = arbitratedIsm,
            runtimeBrirBypassedForSpeaker = ui.Shell.SpatialCoord.RuntimeBrirBypassedForSpeaker,
            sceneHubMeasuredBrirActive = sceneBrir,
            shouldHideChannelUpmix = hideChannelUpmix,
            classicMatrixUpmixing = ui.ShellState.store?.MatrixUpmixing ?? false,
            classicCavernizeUpmix = ui.ShellState.store?.CavernizeUpmix ?? false,
            atmosAwareUpmix = ui.ShellState.store?.AtmosAwareUpmix ?? false,
            neuralSpatialUpmixModeIndex = ui.ShellState.store?.NeuralSpatialUpmixModeIndex ?? 0,
            neuralExecutionBackendIndex = backendIdx,
            neuralOrchestrationModeIndex = ui.ShellState.store?.NeuralOrchestrationModeIndex ?? 0,
            qaMvsepBlockActive = qaBlock,
            qaMvsepBlockUntilUtcMs = ui.ShellState.store?.QaMvsepBlockUntilUtcMs ?? 0L,
            qaMvsepBlockedRequests = blockedReqs,
            canUseMvsepCloud = canUseCloud,
            invariantViolations = violations
        }, new JsonSerializerOptions { WriteIndented = true });
    });

    (int totalViews, int clickableViews) CountInspectableViews() {
        int total = 0;
        int clickable = 0;
        void WalkCount(View v, int depth) {
            if (v == null || depth > 28) {
                return;
            }
            total++;
            if (v.Clickable && v.Enabled) {
                clickable++;
            }
            if (v is ViewGroup vg) {
                int cnt = vg.ChildCount;
                for (int i = 0; i < cnt; i++) {
                    WalkCount(vg.GetChildAt(i), depth + 1);
                }
            }
        }
        if (Inspector is { } inspector) {
            foreach (View r in inspector.GetInspectableUiRoots(includeDialogs: true)) {
                WalkCount(r, 0);
            }
        }
        return (total, clickable);
    }

    public Task<string> GetDspTelemetryJsonAsync() => RunOnUiThreadWithTimeoutAsync(ui, () => {
        MainActivity host = ui.Host;
        var rot = ui.ShellState.playerEngine?.ListenerRotation ?? default;
        var pos = ui.ShellState.playerEngine?.ListenerPosition ?? default;
        return JsonSerializer.Serialize(new {
            headphoneVirtualizer = ui.ShellState.playerEngine?.HeadphoneVirtualizer ?? false,
            environmentType = ui.ShellState.playerEngine?.EnvironmentType.ToString() ?? "",
            audioQuality = ui.ShellState.playerEngine?.AudioQuality.ToString() ?? "",
            distanceSimulation = ui.ShellState.playerEngine?.DistanceSimulation ?? false,
            hybrid714BuildCount = ui.ShellState.playerEngine?.Hybrid714BuildCount ?? 0,
            listenerRotation = new { pitch = SafeRound(rot.X), yaw = SafeRound(rot.Y), roll = SafeRound(rot.Z) },
            listenerPosition = new { x = SafeRound(pos.X), y = SafeRound(pos.Y), z = SafeRound(pos.Z) },
            iso226Enabled = ui.ShellState.store?.Iso226Enabled ?? false,
            lgsrEnabled = ui.ShellState.store?.LgsrEnabled ?? false,
            loudnessNormMode = ui.ShellState.store?.LoudnessNormModeIndex ?? 0,
            headTrackingEnabled = ui.ShellState.store?.HeadTrackingEnabled ?? false,
            headTrackingAvailable = ui.ShellState.headTrackingManager != null,
            proAudioBridgeAvailable = CavernizeAndroid.Audio.NativeProAudioBridge.IsAvailable,
            audioXRuns = AndroidRuntimeTelemetry.BuildAudioXRunObject(ui.ShellState.audioOutput),
            frameMetrics = AndroidRuntimeTelemetry.BuildFrameMetricsObject(),
            thermalStatus = AndroidRuntimeTelemetry.GetThermalStatusCode(host)
        }, BridgeJsonOpts);
    });

    public Task<string> QueryLibraryJsonAsync(string query, int limit, bool musicOnly = false) => RunOnUiThreadWithTimeoutAsync(ui, () => {
        MainActivity host = ui.Host;
        MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot ?? MediaLibraryService.TryLoadCachedSnapshot(host);
        string normQ = CavernizeAndroid.Ui.Music.MusicLibraryIndexController.NormalizeSearchFold(query);
        bool hasQ = !string.IsNullOrEmpty(normQ);
        IEnumerable<LibraryTrackItem> source = snap?.Tracks ?? [];
        if (musicOnly) {
            source = source.Where(t => !t.HasNoAudioTrack && !t.IsVideo && !t.IsLikelyNonMusic);
        }
        IEnumerable<LibraryTrackItem> filtered = source.Where(t =>
            !hasQ ||
            CavernizeAndroid.Ui.Music.MusicLibraryIndexController.MatchesSearchQuery(t.Title, normQ) ||
            CavernizeAndroid.Ui.Music.MusicLibraryIndexController.MatchesSearchQuery(t.Artist, normQ) ||
            CavernizeAndroid.Ui.Music.MusicLibraryIndexController.MatchesSearchQuery(t.AlbumArtist, normQ) ||
            CavernizeAndroid.Ui.Music.MusicLibraryIndexController.MatchesSearchQuery(t.Album, normQ) ||
            CavernizeAndroid.Ui.Music.MusicLibraryIndexController.MatchesSearchQuery(t.FilePath, normQ));
        if (!hasQ) {
            filtered = filtered
                .OrderByDescending(t => !string.IsNullOrWhiteSpace(t.Album) && !t.IsVideo && !t.IsLikelyNonMusic)
                .ThenByDescending(t => t.DurationMs > 0);
        }
        var tracks = filtered
            .Take(Math.Clamp(limit, 1, 100))
            .Select(t => new {
                t.Title,
                t.Artist,
                t.Album,
                t.DurationMs,
                t.FormatBadge,
                t.IsSpatial,
                t.ChannelCount,
                t.FilePath
            })
            .ToList();
        return JsonSerializer.Serialize(new {
            totalTracks = snap?.Tracks?.Count ?? 0,
            returned = tracks.Count,
            musicOnly,
            query = query ?? "",
            tracks
        }, new JsonSerializerOptions { WriteIndented = true });
    });

    public Task<string> DumpUiTreeJsonAsync(int maxDepth, bool includeGeometry = true) =>
        Inspector is { } inspector ? inspector.DumpUiTreeJsonAsync(maxDepth, includeGeometry) : DisposedTask<string>();

    public Task<string> CaptureUiScreenshotJsonAsync(int maxWidth, int quality) =>
        Inspector is { } inspector ? inspector.CaptureUiScreenshotJsonAsync(maxWidth, quality) : DisposedTask<string>();

    public Task<(bool ok, string message)> SwitchTabAsync(int tabIndex, string tabName) =>
        Actions is { } actions ? actions.SwitchTabAsync(tabIndex, tabName) : DisposedTask<(bool, string)>();

    public Task<(bool ok, string message)> PlaybackControlAsync(string action, double? value) =>
        Actions is { } actions ? actions.PlaybackControlAsync(action, value) : DisposedTask<(bool, string)>();

    public Task<(bool ok, string message)> OpenFileAsync(string path, bool autoPlay, int? switchToTab) =>
        Actions is { } actions ? actions.OpenFileAsync(path, autoPlay, switchToTab) : DisposedTask<(bool, string)>();

    public Task<(bool ok, string message)> ExecuteUiActionAsync(string action, string message) =>
        Actions is { } actions ? actions.ExecuteUiActionAsync(action, message) : DisposedTask<(bool, string)>();

    public Task<(bool ok, string message)> ClickUiElementAsync(string textQuery, int index) =>
        Actions is { } actions ? actions.ClickUiElementAsync(textQuery, index) : DisposedTask<(bool, string)>();

    public Task<(bool ok, string json)> UiInteractAsync(JsonElement argsEl) =>
        Actions is { } actions ? actions.UiInteractAsync(argsEl) : DisposedTask<(bool, string)>();

    public Task<(bool ok, string output)> ExecuteOnUiThreadReflectAsync(Func<(bool ok, string output)> fn) =>
        RunOnUiThreadWithTimeoutAsync(ui, fn, 15_000);

    public object GetReflectionRoot(string rootName) {
        return (rootName ?? "").Trim().ToLowerInvariant() switch {
            "activity" or "main" or "this" => ui.Host,
            "ui" or "uicontext" => ui,
            "shellstate" or "state" => ui.ShellState,
            "musicrefs" => ui.MusicRefs,
            "settingsrefs" => ui.SettingsRefs,
            "controllers" => ui.Controllers,
            "store" or "settings" => ui.Store,
            "player" or "engine" => ui.PlayerEngine,
            "audiodevice" or "device" => ui.AudioDeviceProfileManager,
            "headtracking" or "head" => ui.HeadTrackingManager,
            "proaudio" or "usb" => ui.UsbProAudioManager,
            "playback" or "statemanager" => ui.PlaybackStateManager,
            "output" or "audiooutput" => ui.AudioOutput,
            "dialogs" => OneUiModalDialog.GetActiveDialogs(),
            _ => null
        };
    }

    public Task<(List<SelfCheckItem> Checks, List<UiPerfSample> PerfSamples)> RunLiveUiSelfAuditAsync(Action<string> onProgress, CancellationToken ct) =>
        SelfAudit is { } audit
            ? audit.RunLiveUiSelfAuditInternalAsync(onProgress, ct)
            : DisposedTask<(List<SelfCheckItem>, List<UiPerfSample>)>();

    public Task ApplySettingsChangedAsync() => RunOnUiThreadWithTimeoutAsync(ui, () => {
        MainActivity host = ui.Host;
        if (ui.ShellState.store != null) {
            Cavernize.Logic.Spatial.ProAudioMicSource micSrc =
                (Cavernize.Logic.Spatial.ProAudioMicSource)Math.Clamp(ui.ShellState.store.ProAudioMicSource, 0, 2);
            if (ui.ShellState.audioDeviceProfileManager != null && ui.ShellState.audioDeviceProfileManager.PreferredMicSource != micSrc) {
                ui.ShellState.audioDeviceProfileManager.PreferredMicSource = micSrc;
            }
            ui.ShellState.usbProAudioManager?.UpdateMicSource(micSrc);
            if (ui.ShellState.playerEngine != null) {
                if (ui.ShellState.playerEngine.HeadphoneVirtualizer != ui.ShellState.store.HeadphoneVirtualizer) {
                    ui.ShellState.playerEngine.HeadphoneVirtualizer = ui.ShellState.store.HeadphoneVirtualizer;
                }
                ui.ShellState.playerEngine.ApplyLoudnessConfig(ui.ShellState.store.BuildLoudnessConfig());
                ui.ShellState.playerEngine.ApplyTransauralXtcConfig(ui.ShellState.store.BuildTransauralXtcConfig());
                ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();
            }
            if (ui.ShellState.audioOutput != null) {
                if (ui.ShellState.audioOutput.LowLatencyMode != ui.ShellState.store.LowLatencyAudio) {
                    ui.ShellState.audioOutput.LowLatencyMode = ui.ShellState.store.LowLatencyAudio;
                }
                if (ui.ShellState.audioOutput.UsbDacNativeSampleRate != ui.ShellState.store.UsbDacNativeSampleRate) {
                    ui.ShellState.audioOutput.UsbDacNativeSampleRate = ui.ShellState.store.UsbDacNativeSampleRate;
                }
                ui.ShellState.audioOutput.ApplyProAudioConfig(ui.ShellState.store.BuildProAudioConfig());
            }
        }
        // Coalesce full UI refresh onto next frame instead of blocking UI thread synchronously for 39 ms
        ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.All, immediate: false);
        return true;
    });
}
