using Android.Content;
using Android.OS;
using Android.Views;

using Cavern;
using Cavern.CavernSettings;
using Cavern.Format;

using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.External;
using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Platform;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Ui.Settings;

using Path = System.IO.Path;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Orchestrates <see cref="MainActivity"/> startup initialization: theme, logging, playback retention,
/// DSP/neural runtimes, saved instance state restoration, volume listeners, library warm-up,
/// background update probes, and live diagnostic bridge registration.
/// </summary>
public sealed class MainActivityBootstrapController {
    readonly MainUiContext ui;
    bool lastHasRetained;

    /// <summary>Initializes a new <see cref="MainActivityBootstrapController"/> bound to <paramref name="ui"/>.</summary>
    public MainActivityBootstrapController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;

    /// <summary>Runs the complete <see cref="MainActivity"/> startup sequence.</summary>
    public void RunOnCreate(Bundle savedInstanceState) => InitializeCoreAndPlayback(savedInstanceState, null);

    /// <summary>
    /// Initializes core services, retained or fresh playback/neural pipelines, binds <see cref="MainUiContext"/>,
    /// builds the root One UI 9 layout, and finishes post-UI startup wiring.
    /// </summary>
    public void InitializeCoreAndPlayback(Bundle savedInstanceState, Action initUiContext = null) {
        InitializeCoreServices();
        bool hasRetained = InitializePlaybackAndNeural();
        if (initUiContext != null) {
            initUiContext();
        } else {
            ui.BindStateStore(ui.ShellState.playbackStateManager?.StateStore);
        }
        ui.Shell.RootLayout.BuildRootUi();
        FinishStartupAfterUi(savedInstanceState, hasRetained);
    }

    /// <summary>Initializes theme, logging, QoS hooks, playback service binding, settings store, FFmpeg/truehdd, and render models.</summary>
    public void InitializeCoreServices() {
        MainActivity host = Host;
        Context appContext = host.ApplicationContext ?? host;
        OneUiTheme.Initialize(host);
        AppLogger.Initialize(appContext);
        AndroidRuntimeTelemetry.InstallGlobalComputeQoSHooks(appContext);
        _ = Task.Run(() => AudioQualityAnalyzer.EnsureCacheLoaded(appContext));

        ui.ShellState.playbackStateManager = PlaybackStateManager.GetOrCreate(appContext);
        ui.PlaybackStateManager = ui.ShellState.playbackStateManager;
        ui.BindStateStore(ui.ShellState.playbackStateManager?.StateStore);
        ui.ShellState.playbackServiceConnection = new CavernizeAndroid.Ui.Shell.MainEventWiringController.PlaybackServiceConnection(host);
        CavernizePlaybackService.BindFromContext(appContext, ui.ShellState.playbackServiceConnection);

        ui.Shell.InsetsBack.ConfigureEdgeToEdgeWindow(host.Window);
        host.VolumeControlStream = Android.Media.Stream.Music;
        AndroidRuntimeTelemetry.AttachFrameMetrics(host);

        ui.ShellState.store = new AppSettingsStore(appContext);
        ui.Store = ui.ShellState.store;
        ui.ShellState.store.ApplyGlobals();
        LiveDiagnosticBridgeService.PrewarmPairSecretCacheAsync(ui.ShellState.store);
        OnnxRuntimeInstallerService.PrewarmStatusCacheAsync(appContext);
        AppLogger.LogAudioConfigSnapshot(ui.ShellState.store);
        ui.ShellState.upmixingSettings = new AndroidUpmixingSettings(ui.ShellState.store);
        ui.UpmixingSettings = ui.ShellState.upmixingSettings;
        ui.ShellState.renderingSettings = new AndroidRenderingSettings(ui.ShellState.store);
        ui.RenderingSettings = ui.ShellState.renderingSettings;
        ui.ShellState.ffmpeg = new AndroidFFmpegRunner(_ => { });
        ui.Ffmpeg = ui.ShellState.ffmpeg;
        ResolveFfmpegAndTruehdd(appContext);

        RenderTarget[] allTargets = RenderTarget.Targets;
        host.RenderTarget = allTargets[Math.Clamp(ui.ShellState.store.RenderTargetIndex, 0, allTargets.Length - 1)];
        ExportFormat[] allFormats = ExportFormat.GetFormats();
        host.ExportFormat = allFormats[Math.Clamp(ui.ShellState.store.ExportFormatIndex, 0, allFormats.Length - 1)];

        ui.ShellState.environment = new ConversionEnvironment(host);
        ui.Environment = ui.ShellState.environment;
        ui.ShellState.report = new PostRenderReport(ui.ShellState.environment.Listener);
        ui.Report = ui.ShellState.report;
        ui.ShellState.renderQueue = new Cavernize.Logic.Models.Queue(host);
        ui.RenderQueue = ui.ShellState.renderQueue;
    }

    /// <summary>Restores retained or constructs fresh audio/playback components, initializes ONNX neural services, and attaches handlers.</summary>
    public bool InitializePlaybackAndNeural() {
        MainActivity host = Host;
        Context appContext = host.ApplicationContext ?? host;
        bool hasRetained = ui.ShellState.playbackStateManager.TryGetRetainedComponents(
            out RealtimePlayerEngine retEngine,
            out AndroidAudioOutput retAudio,
            out UsbProAudioDeviceManager retUsb,
            out HeadTrackingManager retHead,
            out AudioDeviceProfileManager retProfiles,
            out MediaPlaybackNotificationManager retNotif) &&
            retEngine != null &&
            retAudio != null &&
            retUsb != null &&
            retHead != null &&
            retProfiles != null &&
            retNotif != null;
        lastHasRetained = hasRetained;

        if (hasRetained) {
            ui.ShellState.playerEngine = retEngine;
            ui.ShellState.audioOutput = retAudio;
            ui.ShellState.usbProAudioManager = retUsb;
            ui.ShellState.headTrackingManager = retHead;
            ui.ShellState.audioDeviceProfileManager = retProfiles;
            ui.ShellState.mediaNotification = retNotif;
            SyncPlaybackComponentsToUi();
            if (ui.ShellState.playbackStateManager.TryGetRetainedMediaState(out RetainedMediaSessionState retainedMedia, out long retainedEpoch) &&
                retainedMedia != null) {
                ui.ShellState.lastSyncedMediaEpoch = retainedEpoch;
                ui.SetLoadedFile(retainedMedia.LoadedFile);
                ui.ShellState.selectedTrack = retainedMedia.SelectedTrack;
                ui.ShellState.decodedTrueHDTrack = retainedMedia.DecodedTrueHDTrack;
                ui.ShellState.activeTrueHDSessionDir = retainedMedia.ActiveTrueHDSessionDir;
                ui.ShellState.activeFallbackSessionDir = retainedMedia.ActiveFallbackSessionDir;
                ui.ShellState.activeLosslessTwin = retainedMedia.ActiveLosslessTwin;
                ui.ShellState.currentMediaMeta = retainedMedia.CurrentMediaMeta;
                ui.ShellState.currentMediaUri = retainedMedia.CurrentMediaUri;
                ui.Media.Binding.SwapEngineOwnedResources(
                    host.LoadedFile,
                    ui.ShellState.decodedTrueHDTrack,
                    ui.ShellState.activeFallbackSessionDir,
                    ui.ShellState.activeTrueHDSessionDir);
            }
        } else {
            ui.ShellState.playerEngine = new RealtimePlayerEngine {
                HeadphoneVirtualizer = ui.ShellState.store.HeadphoneVirtualizer,
                DistanceSimulation = ui.ShellState.store.DistanceSimulation,
                VolumeRolloff = (Rolloffs)Math.Clamp(ui.ShellState.store.VolumeRolloffIndex, 0, 3),
                Volume = 1.0f,
                LFEVolume = ui.ShellState.store.LfeVolume,
                EnvironmentType = (Environments)Math.Clamp(ui.ShellState.store.EnvironmentTypeIndex, 0, 3),
                EnvironmentSize = new System.Numerics.Vector3(ui.ShellState.store.RoomSizeX, ui.ShellState.store.RoomSizeY, ui.ShellState.store.RoomSizeZ),
                AudioQuality = (QualityModes)Math.Clamp(ui.ShellState.store.AudioQualityIndex, 0, 3),
                UsbDacNativeSampleRateEnabled = ui.ShellState.store.UsbDacNativeSampleRate,
                HeadTrackingPredictionMs = ui.ShellState.store.HeadTrackingPredictionMs,
                PropagationDelay6DoFEnabled = ui.ShellState.store.PropagationDelay6DoFEnabled
            };
            ui.ShellState.audioOutput = new AndroidAudioOutput(ui.ShellState.playerEngine) {
                LowLatencyMode = ui.ShellState.store.LowLatencyAudio,
                UsbDacNativeSampleRate = ui.ShellState.store.UsbDacNativeSampleRate
            };
            ui.ShellState.usbProAudioManager = new UsbProAudioDeviceManager(appContext);
            ui.ShellState.audioOutput.AttachUsbManager(ui.ShellState.usbProAudioManager);
            ui.ShellState.audioOutput.ApplyProAudioConfig(ui.ShellState.store.BuildProAudioConfig());

            ui.ShellState.mediaNotification?.Dispose();
            ui.ShellState.mediaNotification = new MediaPlaybackNotificationManager(appContext);

            ui.PlayerEngine = ui.ShellState.playerEngine;
            ui.AudioOutput = ui.ShellState.audioOutput;
            ui.UsbProAudioManager = ui.ShellState.usbProAudioManager;
            ui.MediaNotification = ui.ShellState.mediaNotification;

            BinauralProfileService.SyncToSceneHub(ui.ShellState.playerEngine.SceneHub, ui.ShellState.store, S);
            ui.ShellState.playerEngine.HeadphoneVirtualizer = ui.ShellState.store.HeadphoneVirtualizer;
            ui.ShellState.playerEngine.ApplyPersonalizationConfig(ui.ShellState.store.BuildPersonalizationConfig());
            ui.ShellState.playerEngine.ApplyLoudnessConfig(ui.ShellState.store.BuildLoudnessConfig());
            ui.ShellState.playerEngine.ApplyTransauralXtcConfig(ui.ShellState.store.BuildTransauralXtcConfig());
            ui.Shell.SpatialCoord.ApplyArbitratedExternalizationAndBrirBypass();

            ui.ShellState.audioDeviceProfileManager = new AudioDeviceProfileManager(appContext, ui.ShellState.store, ui.ShellState.playerEngine);
            ui.ShellState.headTrackingManager = new HeadTrackingManager(appContext, ui.ShellState.store, ui.ShellState.playerEngine, ui.ShellState.audioOutput);
            SyncPlaybackComponentsToUi();
        }

        StemExtractor.TextResolver = key => AndroidStrings.Active[key];
        ui.ShellState.neuralRuntime = new NativeOnnxRuntimeBridge(appContext) {
            PreferredQuantizationMode = (NeuralQuantizationMode)Math.Clamp(ui.ShellState.store.NeuralQuantizationModeIndex, 0, 3),
            QnnContextCacheEnabled = ui.ShellState.store.NeuralQnnContextCacheEnabled
        };
        ui.ShellState.neuralTrackCache = new NeuralTrackCacheService(appContext, (long)ui.ShellState.store.NeuralTrackCacheMaxMb * 1024L * 1024L) {
            IsEnabled = ui.ShellState.store.NeuralTrackCacheEnabled,
            CompressionMode = (NeuralTrackCacheCompressionMode)ui.ShellState.store.NeuralTrackCacheCompressionIndex
        };
        long initialCacheLimitBytes = (long)ui.ShellState.store.NeuralTrackCacheMaxMb * 1024L * 1024L;
        NeuralTrackCacheService cacheRef = ui.ShellState.neuralTrackCache;
        _ = Task.Run(() => {
            try { cacheRef.EvictToLimit(initialCacheLimitBytes); } catch { }
        });
        ui.ShellState.neuralOrchestrator = new NeuralPipelineOrchestrator(ui.ShellState.neuralRuntime, ui.ShellState.neuralRuntime, ui.ShellState.neuralTrackCache);
        ui.NeuralRuntime = ui.ShellState.neuralRuntime;
        ui.NeuralTrackCache = ui.ShellState.neuralTrackCache;
        ui.NeuralOrchestrator = ui.ShellState.neuralOrchestrator;

        if (!hasRetained) {
            ui.ShellState.playerEngine.ApplyNeuralConfig(ui.ShellState.store.BuildNeuralAudioConfig());
            ui.ShellState.playerEngine.ApplyLgsrConfig(ui.ShellState.store.BuildLgsrConfig());
            float[] savedVoiceprint = ui.ShellState.store.GetMicVoiceprintBands();
            if (savedVoiceprint != null) {
                ui.ShellState.playerEngine.VocalMixMatchStage.ApplyMicVoiceprint(savedVoiceprint, ui.ShellState.store.BuildVocalMacroSettings());
            } else {
                ui.ShellState.playerEngine.VocalMixMatchStage.ApplyVocalProfile(
                    ui.ShellState.playerEngine.VocalMixMatchStage.ActiveDna,
                    ui.ShellState.store.BuildVocalMacroSettings());
            }
        }
        ui.Settings.SyncNeuralRuntimeDiagnosticsSafe();

        ui.Sound.StartOffUiSceneAndOnnxWarmupAsyncSafe();
        ui.Shell.Events.AttachManagedComponentEventHandlers();
        ui.ShellState.playbackOwnerToken = ui.ShellState.playbackStateManager.AttachManagedComponents(
            ui.ShellState.playerEngine,
            ui.ShellState.audioOutput,
            ui.ShellState.usbProAudioManager,
            ui.ShellState.headTrackingManager,
            ui.ShellState.audioDeviceProfileManager,
            ui.ShellState.mediaNotification,
            ui.ShellState.store);
        return hasRetained;
    }

    /// <summary>Completes post-UI startup using the retention flag from <see cref="InitializePlaybackAndNeural"/>.</summary>
    public void FinishStartupAfterUi(Bundle savedInstanceState) => FinishStartupAfterUi(savedInstanceState, lastHasRetained);

    /// <summary>
    /// Restores UI state from <paramref name="savedInstanceState"/>, registers volume listeners,
    /// starts library/telemetry/intent pipelines, checks updates, and activates the live diagnostic bridge.
    /// </summary>
    public void FinishStartupAfterUi(Bundle savedInstanceState, bool hasRetained) {
        MainActivity host = Host;
        RestoreSavedInstanceState(savedInstanceState, hasRetained);
        ui.Shell.Touch.RegisterSystemVolumeListeners();
        ui.Music.VolumeSub.SyncUiFromSystemMediaVolume(updateEngine: true);
        if (!hasRetained) {
            ui.ShellState.audioDeviceProfileManager.Start();
            ui.ShellState.usbProAudioManager.Start();
            ui.ShellState.audioOutput.UpdateOutputRoute(ui.ShellState.audioDeviceProfileManager.CurrentDevice);
            ui.ShellState.headTrackingManager.ApplySettings();
            ui.Shell.SpatialCoord.NotifyUiDomainChanged(UiStateDomain.SpatialOutput | UiStateDomain.Neural | UiStateDomain.Settings, immediate: true);
        } else {
            if (ui.ShellState.playerEngine.SourceItems != null && ui.ShellState.playerEngine.SourceItems.Count > 0) {
                ui.SetLiveTrackSourceItems();
            }
            if (host.LoadedFile != null) {
                ui.Shell.RootLayout.SetWorkspaceHeaderText(!string.IsNullOrWhiteSpace(ui.ShellState.currentMediaMeta?.Title)
                    ? ui.ShellState.currentMediaMeta.Title
                    : Path.GetFileName(host.LoadedFile.Path));
                ui.Shell.Explorer.RebuildInlineTrackList();
                ui.Music.NowPlaying.RefreshMusicPlayerUi();
            }
            ui.Shell.SpatialCoord.NotifyUiDomainChanged(
                UiStateDomain.Room3D | UiStateDomain.StudioExport | UiStateDomain.SpatialOutput | UiStateDomain.Neural | UiStateDomain.Settings | UiStateDomain.Playback,
                immediate: true);
        }
        ui.Shell.Permissions.RequestMediaPermissionsIfNeeded();
        ui.Music.Library.ScheduleLibraryLoadAndRenderAsync(loadCacheFromDisk: true);
        ui.ShellState.uiHandler?.PostDelayed(() => {
            if (!ui.ShellState.uiDestroyed && !ui.MusicRefs.isLibraryScanning && ui.Shell.Permissions.HasAnyMediaReadPermission()) {
                ui.Music.Library.RefreshLibraryScanAsync(force: false);
            }
        }, 650);
        ui.Sound.Transport.StartTelemetryTimer();

        if (host.Intent != null) {
            ui.Shell.Permissions.HandleIncomingIntent(host.Intent);
        }
        _ = ui.Shell.Helpers.CheckFFmpegUpdateAsync(silent: true);
        _ = ui.Shell.Helpers.CheckTruehddUpdateAsync(silent: true);
        _ = ui.Settings.OnnxImport.CheckOnnxRuntimeUpdateAsync(silent: true);
        if (ui.ShellState.store.AutoCheckUpdates) {
            _ = ui.Shell.Helpers.CheckForUpdatesAsync(silent: true);
        }
        AppLogger.CriticalEventLogged += OnCriticalLogEvent;
        CloudLogSyncService.TriggerStartupCrashSyncIfNeeded(host, ui.ShellState.store, _ => {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.ShellState.uiDestroyed) {
                    ui.Controllers.Get<SettingsDiagnosticsController>()?.RefreshLogSummaryLabel();
                }
            });
        });
        SchedulePostUpdateSelfCheckIfNeeded();
        LiveDiagnosticBridgeService.RegisterAppHost(host);
        LiveDiagnosticBridgeService.StateChanged += OnLiveBridgeStateChanged;
        LiveDiagnosticBridgeService.StartDirectAgentBridge(host, ui.ShellState.store);
        if (OmniBridgeIpcReceiver.IsOmniAgentInstalledWithMatchingSignature(host)) {
            LiveBridgeWakeService.Stop(host);
            OmniBridgeIpcReceiver.NotifyOmniAgentWake(host);
        } else {
            LiveBridgeWakeService.SyncStandbyState(host, ui.ShellState.store);
        }
    }

    /// <summary>Refreshes the settings diagnostic summary label when live bridge state changes.</summary>
    public void OnLiveBridgeStateChanged() {
        ui.RunOnUiThreadSafe(() => {
            if (!ui.ShellState.uiDestroyed) {
                ui.Controllers.Get<SettingsDiagnosticsController>()?.RefreshLogSummaryLabel();
            }
        });
    }

    /// <summary>Schedules a non-blocking post-update self-diagnostic check once per installed build code.</summary>
    public void SchedulePostUpdateSelfCheckIfNeeded() {
        MainActivity host = Host;
        if (ui.ShellState.store == null || !ui.ShellState.store.AutoSelfCheckAfterUpdate) {
            return;
        }
        (_, long installedBuild) = AppUpdateService.GetInstalledVersion(host);
        if (installedBuild <= 0 || ui.ShellState.store.LastSelfCheckBuildCode == installedBuild) {
            return;
        }
        _ = Task.Run(async () => {
            try {
                await Task.Delay(4500).ConfigureAwait(false);
                if (ui.ShellState.uiDestroyed) {
                    return;
                }
                SelfCheckReport report = await SelfDiagnosticEngine.RunAsync(host, ui.ShellState.store, fullSuite: false).ConfigureAwait(false);
                ui.ShellState.store.LastSelfCheckBuildCode = installedBuild;
                ui.ShellState.store.LastSelfCheckUtc = report.ExecutedAtUtc;
                ui.ShellState.store.LastSelfCheckSummary = report.CompactSummary;
                if (CloudLogSyncService.IsConfigured(ui.ShellState.store)) {
                    _ = await CloudLogSyncService.UploadSelfCheckReportAsync(host, ui.ShellState.store, report, "post_update").ConfigureAwait(false);
                }
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.ShellState.uiDestroyed) {
                        ui.Controllers.Get<SettingsDiagnosticsController>()?.RefreshLogSummaryLabel();
                    }
                });
            } catch {
                // Never disrupt startup
            }
        });
    }

    /// <summary>Triggers automatic cloud error log sync when a critical log event occurs.</summary>
    public void OnCriticalLogEvent(string _) {
        MainActivity host = Host;
        if (ui.ShellState.uiDestroyed || ui.ShellState.store == null) {
            return;
        }
        CloudLogSyncService.ScheduleAutoErrorSyncIfEnabled(host, ui.ShellState.store, _ => {
            ui.RunOnUiThreadSafe(() => {
                if (!ui.ShellState.uiDestroyed) {
                    ui.Controllers.Get<SettingsDiagnosticsController>()?.RefreshLogSummaryLabel();
                }
            });
        });
    }

    void ResolveFfmpegAndTruehdd(Context appContext) {
        MainActivity host = Host;
        string resolvedFfmpeg = FFmpegInstallerService.ResolveExistingFFmpegPath(appContext, ui.ShellState.store);
        if (!string.IsNullOrEmpty(resolvedFfmpeg)) {
            ui.ShellState.ffmpeg.Location = resolvedFfmpeg;
            AppLogger.Info($"FFmpeg resolved at '{resolvedFfmpeg}' (Found={ui.ShellState.ffmpeg.Found})");
        }

        string resolvedTruehdd = TruehddInstallerService.ResolveExistingTruehddPath(appContext, ui.ShellState.store);
        if (!string.IsNullOrEmpty(resolvedTruehdd)) {
            Truehdd.CustomExecutablePath = resolvedTruehdd;
            AppLogger.Info($"truehdd resolved at '{resolvedTruehdd}'");
        }
        Truehdd.TempWorkingDirectory = TrueHDDecoderService.GetWorkRoot(appContext);
        Truehdd.OnCommandCompleted = AppLogger.LogTruehdd;
        Truehdd.FallbackTrackExtractor = (srcTrack, destThd, prog, ct) => {
            if (!ui.ShellState.ffmpeg.Found) {
                return false;
            }
            string inputPath = host.LoadedFile?.Path ?? srcTrack.Path;
            if (string.IsNullOrEmpty(inputPath) || !File.Exists(inputPath)) {
                return false;
            }
            ContainerProbeResult probe = TrueHDDecoderService.ProbeContainerWithFFmpeg(ui.ShellState.ffmpeg.Location, inputPath);
            ProbedAudioStream stream = probe.AudioStreams.FirstOrDefault(s => s.IsTrueHD && s.AudioOrdinal == srcTrack.Index)
                ?? probe.AudioStreams.FirstOrDefault(s => s.IsTrueHD);
            if (stream == null) {
                return false;
            }
            return TrueHDDecoderService.ExtractAudioStreamWithFFmpeg(
                ui.ShellState.ffmpeg.Location, inputPath, stream.StreamIndex, destThd, "truehd", probe.DurationSeconds,
                (p, _) => prog?.Invoke(p), ct);
        };
        _ = Task.Run(() => {
            try { TrueHDDecoderService.CleanupOrphanedCache(appContext); } catch { }
            try { ui.Neural.CleanupOrphanedMvsepTempFilesSafe(); } catch { }
        });
    }

    void SyncPlaybackComponentsToUi() {
        MainActivity host = Host;
        ui.PlayerEngine = ui.ShellState.playerEngine;
        ui.AudioOutput = ui.ShellState.audioOutput;
        ui.AudioDeviceProfileManager = ui.ShellState.audioDeviceProfileManager;
        ui.UsbProAudioManager = ui.ShellState.usbProAudioManager;
        ui.HeadTrackingManager = ui.ShellState.headTrackingManager;
        ui.MediaNotification = ui.ShellState.mediaNotification;
    }

    void RestoreSavedInstanceState(Bundle savedInstanceState, bool hasRetained) {
        if (savedInstanceState == null) {
            return;
        }
        MainActivity host = Host;
        ui.ShellState.fileDetailsExpanded = savedInstanceState.GetBoolean("cavern_file_details_expanded", ui.ShellState.fileDetailsExpanded);
        ui.Shell.Explorer.UpdateInlineTrackListVisibility();
        if (!hasRetained && host.LoadedFile == null) {
            string savedPath = savedInstanceState.GetString("cavern_last_track_path", "");
            if (!string.IsNullOrEmpty(savedPath) && File.Exists(savedPath)) {
                ui.ShellState.uiHandler?.Post(() => {
                    if (ui.IsUiAlive && host.LoadedFile == null && !ui.ShellState.isOperationRunning) {
                        ui.Media.Loader.OpenLocalPathWithFallbackAsync(savedPath, switchToTab: null, autoPlay: false);
                    }
                });
            }
        }
        int restoredTab = savedInstanceState.GetInt("cavern_active_tab", ui.ShellState.activeTab);
        if (ui.ShellState.tabContainers == null || ui.ShellState.tabContainers.Length == 0) {
            return;
        }
        int clampedTab = Math.Clamp(restoredTab, 0, ui.ShellState.tabContainers.Length - 1);
        if (clampedTab == ui.ShellState.activeTab) {
            return;
        }
        ui.ShellState.activeTab = clampedTab;
        for (int i = 0; i < ui.ShellState.tabContainers.Length; i++) {
            if (ui.ShellState.tabContainers[i] != null) {
                ui.ShellState.tabContainers[i].Visibility = i == ui.ShellState.activeTab ? ViewStates.Visible : ViewStates.Gone;
                ui.ShellState.tabContainers[i].TranslationX = 0f;
                ui.ShellState.tabContainers[i].Alpha = 1f;
                ui.ShellState.tabContainers[i].ScaleX = 1f;
                ui.ShellState.tabContainers[i].ScaleY = 1f;
            }
        }
        ui.Shell.Navigation.UpdateTabButtonStyles(animate: false);
        ui.Music.MiniPlayer.UpdateTopShellHeaderTitle();
        ui.Shell.InsetsBack.SyncPredictiveBackRegistration();
        if (ui.ShellState.activeTab == 1) {
            ui.Settings.HubNav.RefreshSettingsCategorySubtitles();
            ui.Sound.Hub.RefreshSoundHubCardsUi();
        } else if (ui.ShellState.activeTab == 2) {
            ui.Export.Tab.SyncUnifiedExportQueueUi();
        }
    }
}
