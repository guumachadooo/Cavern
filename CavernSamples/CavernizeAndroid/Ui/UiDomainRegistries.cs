using Android.Animation;
using Android.OS;

using CavernizeAndroid.Ui.Diagnostics;
using CavernizeAndroid.Ui.Export;
using CavernizeAndroid.Ui.Media;
using CavernizeAndroid.Ui.Music;
using CavernizeAndroid.Ui.Neural;
using CavernizeAndroid.Ui.Settings;
using CavernizeAndroid.Ui.Shell;
using CavernizeAndroid.Ui.Sound;

namespace CavernizeAndroid.Ui;

/// <summary>Lazy typed registry for Shell lifecycle, layout, navigation, and helper controllers.</summary>
public sealed class ShellControllers(MainUiContext ui) {
    public UiHelpersController Helpers => ui.Controllers.GetOrCreate(() => new UiHelpersController(ui));
    public NavigationShellController Navigation => ui.Controllers.GetOrCreate(() => new NavigationShellController(ui));
    public PermissionsAndIntentsController Permissions => ui.Controllers.GetOrCreate(() => new PermissionsAndIntentsController(ui));
    public FileExplorerLauncherController Explorer => ui.Controllers.GetOrCreate(() => new FileExplorerLauncherController(ui));
    public ModularBlocksController Modular => ui.Controllers.GetOrCreate(() => new ModularBlocksController(ui));
    public SpatialCoordinatorController SpatialCoord => ui.Controllers.GetOrCreate(() => new SpatialCoordinatorController(ui));
    public RoomSignalUiController RoomSignal => ui.Controllers.GetOrCreate(() => new RoomSignalUiController(ui));
    public MainActivityBootstrapController Bootstrap => ui.Controllers.GetOrCreate(() => new MainActivityBootstrapController(ui));
    public MainEventWiringController Events => ui.Controllers.GetOrCreate(() => new MainEventWiringController(ui));
    public MainTouchAndSystemController Touch => ui.Controllers.GetOrCreate(() => new MainTouchAndSystemController(ui));
    public MainRootLayoutController RootLayout => ui.Controllers.GetOrCreate(() => new MainRootLayoutController(ui));
    public MainInsetsAndBackController InsetsBack => ui.Controllers.GetOrCreate(() => new MainInsetsAndBackController(ui));
    public MainActivityTeardownController Teardown => ui.Controllers.GetOrCreate(() => new MainActivityTeardownController(ui));

    public ValueAnimator TabStripAnimator {
        get => ui.Controllers.Get<NavigationShellController>()?.TabStripAnimator;
        set {
            if (value == null) {
                if (ui.Controllers.TryGet(out NavigationShellController ctrl)) {
                    ctrl.TabStripAnimator = null;
                }
            } else {
                Navigation.TabStripAnimator = value;
            }
        }
    }
}

/// <summary>Lazy typed registry for Media loading, binding, variant swap, and TrueHD controllers.</summary>
public sealed class MediaControllers(MainUiContext ui) {
    public MediaLoaderController Loader => ui.Controllers.GetOrCreate(() => new MediaLoaderController(ui));
    public MediaTrackBindingController Binding => ui.Controllers.GetOrCreate(() => new MediaTrackBindingController(ui));
    public MediaVariantSwitchController Variant => ui.Controllers.GetOrCreate(() => new MediaVariantSwitchController(ui));
    public MediaTrueHdFallbackController TrueHd => ui.Controllers.GetOrCreate(() => new MediaTrueHdFallbackController(ui));

    public void DrainAndDisposeMediaOnDestroySafe() => Loader?.DrainAndDisposeMediaOnDestroy();
    public void RecordActiveTrackMeasuredLoudnessIfValidSafe() => Loader?.RecordActiveTrackMeasuredLoudnessIfValid();
}

/// <summary>Lazy typed registry for Music, Library, NowPlaying, and Lyrics UI controllers.</summary>
public sealed class MusicControllers(MainUiContext ui) {
    public MusicPlayerCoreController Core => ui.Controllers.GetOrCreate(() => new MusicPlayerCoreController(ui));
    public MusicPlayerSectionBuilder Sections => ui.Controllers.GetOrCreate(() => new MusicPlayerSectionBuilder(ui));
    public MusicQueueNavigationController Queue => ui.Controllers.GetOrCreate(() => new MusicQueueNavigationController(ui));
    public NowPlayingSheetController NowPlayingSheet => ui.Controllers.GetOrCreate(() => new NowPlayingSheetController(ui));
    public MiniPlayerBarController MiniPlayer => ui.Controllers.GetOrCreate(() => new MiniPlayerBarController(ui));
    public MusicLibraryController Library => ui.Controllers.GetOrCreate(() => new MusicLibraryController(ui));
    public MusicLibraryIndexController LibraryIndex => ui.Controllers.GetOrCreate(() => new MusicLibraryIndexController(ui));
    public MusicLibraryFilterModalController LibraryFilter => ui.Controllers.GetOrCreate(() => new MusicLibraryFilterModalController(ui));
    public MusicLibraryViewsController LibraryViews => ui.Controllers.GetOrCreate(() => new MusicLibraryViewsController(ui));
    public MusicLibraryRowBuilder LibraryRows => ui.Controllers.GetOrCreate(() => new MusicLibraryRowBuilder(ui));
    public MusicLibraryTabCacheController LibraryTabCache => ui.Controllers.GetOrCreate(() => new MusicLibraryTabCacheController(ui));
    public MusicNowPlayingController NowPlaying => ui.Controllers.GetOrCreate(() => new MusicNowPlayingController(ui));
    public MusicNowPlayingFormatPillController FormatPill => ui.Controllers.GetOrCreate(() => new MusicNowPlayingFormatPillController(ui));
    public MusicLyricsSingDockController LyricsSing => ui.Controllers.GetOrCreate(() => new MusicLyricsSingDockController(ui));
    public MusicModalsController Modals => ui.Controllers.GetOrCreate(() => new MusicModalsController(ui));
    public MusicModalsOnlineController OnlineModals => ui.Controllers.GetOrCreate(() => new MusicModalsOnlineController(ui));
    public MusicVolumeAndSubtitleController VolumeSub => ui.Controllers.GetOrCreate(() => new MusicVolumeAndSubtitleController(ui));
    public MusicVideoFullscreenController VideoFullscreen => ui.Controllers.GetOrCreate(() => new MusicVideoFullscreenController(ui));

    public void CancelLibraryRenderPumpSafe() => ui.Controllers.Get<MusicLibraryIndexController>()?.CancelLibraryRenderPump();

    public void ExitVideoFullscreenIfNeededSafe() {
        if (ui.MusicRefs.fullscreenVideoDlg != null) {
            VideoFullscreen.ExitVideoFullscreenIfNeeded();
        }
    }
}

/// <summary>Lazy typed registry for Sound Hub, 3D Room, Stage Controls, QuickEQ, and FilterStudio controllers.</summary>
public sealed class SoundControllers(MainUiContext ui) {
    public SoundHubController Hub => ui.Controllers.GetOrCreate(() => new SoundHubController(ui));
    public QuickEqController QuickEq => ui.Controllers.GetOrCreate(() => new QuickEqController(ui));
    public PresetsAndSymbiosisController Presets => ui.Controllers.GetOrCreate(() => new PresetsAndSymbiosisController(ui));
    public SpatialV42Controller SpatialV42 => ui.Controllers.GetOrCreate(() => new SpatialV42Controller(ui));
    public FilterStudioController FilterStudio => ui.Controllers.GetOrCreate(() => new FilterStudioController(ui));
    public ExportToolsController ExportTools => ui.Controllers.GetOrCreate(() => new ExportToolsController(ui));
    public StageXRayControlsController XRay => ui.Controllers.GetOrCreate(() => new StageXRayControlsController(ui));
    public StageMixerRowController MixerRows => ui.Controllers.GetOrCreate(() => new StageMixerRowController(ui));
    public PlayerTabController PlayerTab => ui.Controllers.GetOrCreate(() => new PlayerTabController(ui));
    public Room3DSceneController Room3D => ui.Controllers.GetOrCreate(() => new Room3DSceneController(ui));
    public RoomTransportAndTelemetryController Transport => ui.Controllers.GetOrCreate(() => new RoomTransportAndTelemetryController(ui));

    public void CancelV42BackgroundTasksSafe() => ui.Controllers.Get<SpatialV42Controller>()?.CancelBackgroundTasks();

    public void StartOffUiSceneAndOnnxWarmupAsyncSafe() {
        if (!ui.ShellState.uiDestroyed) {
            SpatialV42.StartOffUiSceneAndOnnxWarmupAsync();
        } else if (Looper.MainLooper != null) {
            new Handler(Looper.MainLooper).Post(() => {
                if (!ui.ShellState.uiDestroyed) {
                    SpatialV42.StartOffUiSceneAndOnnxWarmupAsync();
                }
            });
        }
    }
}

/// <summary>Lazy typed registry for Neural Prep, Lossless Twin, MVSEP, Vocal DNA, and Cache controllers.</summary>
public sealed class NeuralControllers(MainUiContext ui) {
    public NeuralTwinAndAlignmentController Twin => ui.Controllers.GetOrCreate(() => new NeuralTwinAndAlignmentController(ui));
    public NeuralMvsepController Mvsep => ui.Controllers.GetOrCreate(() => new NeuralMvsepController(ui));
    public NeuralVocalDnaController VocalDna => ui.Controllers.GetOrCreate(() => new NeuralVocalDnaController(ui));
    public NeuralCacheInspectorController CacheInspector => ui.Controllers.GetOrCreate(() => new NeuralCacheInspectorController(ui));
    public NeuralPrepController Prep => ui.Controllers.GetOrCreate(() => new NeuralPrepController(ui));
    public NeuralPlayAiController PlayAi => ui.Controllers.GetOrCreate(() => new NeuralPlayAiController(ui));
    public NeuralTrueHdPrepController TrueHdPrep => ui.Controllers.GetOrCreate(() => new NeuralTrueHdPrepController(ui));

    public void ClearSessionLosslessTwinCacheSafe(bool disposeActive = false) {
        if (ui.Controllers.TryGet(out NeuralTwinAndAlignmentController ctrl)) {
            ctrl.ClearSessionLosslessTwinCache(disposeActive);
        } else if (disposeActive && ui.ShellState.activeLosslessTwin != null) {
            try { ui.ShellState.activeLosslessTwin.Dispose(); } catch { }
        }
    }

    public void CleanupOrphanedMvsepTempFilesSafe() => NeuralMvsepController.CleanupOrphanedMvsepTempFiles(ui.Host);
}

/// <summary>Lazy typed registry for Export, Converter, Extractor, and Studio Export controllers.</summary>
public sealed class ExportControllers(MainUiContext ui) {
    public ExportTabController Tab => ui.Controllers.GetOrCreate(() => new ExportTabController(ui));
    public ExportJobRunnerController JobRunner => ui.Controllers.GetOrCreate(() => new ExportJobRunnerController(ui));
    public ConverterTabController ConverterTab => ui.Controllers.GetOrCreate(() => new ConverterTabController(ui));
    public ConverterClassicController ConverterClassic => ui.Controllers.GetOrCreate(() => new ConverterClassicController(ui));
    public ConverterTrackInfoController ConverterTrackInfo => ui.Controllers.GetOrCreate(() => new ConverterTrackInfoController(ui));
    public ExtractorTabController ExtractorTab => ui.Controllers.GetOrCreate(() => new ExtractorTabController(ui));
    public ExtractorWorkflowController ExtractorWorkflow => ui.Controllers.GetOrCreate(() => new ExtractorWorkflowController(ui));
    public StudioExportController Studio => ui.Controllers.GetOrCreate(() => new StudioExportController(ui));
    public StudioExportCardBuilder StudioCards => ui.Controllers.GetOrCreate(() => new StudioExportCardBuilder(ui));
    public StudioExportJobBuilder StudioJob => ui.Controllers.GetOrCreate(() => new StudioExportJobBuilder(ui));
    public StudioPerformanceRecorderController StudioPerf => ui.Controllers.GetOrCreate(() => new StudioPerformanceRecorderController(ui));
}

/// <summary>Lazy typed registry for Settings hub, audio, spatial, headphone, neural, pro-audio, and diagnostics controllers.</summary>
public sealed class SettingsControllers(MainUiContext ui) {
    public SettingsCoreController Core => ui.Controllers.GetOrCreate(() => new SettingsCoreController(ui));
    public SettingsCoreQueueController Queue => ui.Controllers.GetOrCreate(() => new SettingsCoreQueueController(ui));
    public SettingsHubNavigationController HubNav => ui.Controllers.GetOrCreate(() => new SettingsHubNavigationController(ui));
    public SettingsSearchAndProController SearchPro => ui.Controllers.GetOrCreate(() => new SettingsSearchAndProController(ui));
    public SettingsAudioController Audio => ui.Controllers.GetOrCreate(() => new SettingsAudioController(ui));
    public SettingsAudioLoudnessController Loudness => ui.Controllers.GetOrCreate(() => new SettingsAudioLoudnessController(ui));
    public SettingsExternalizationController Externalization => ui.Controllers.GetOrCreate(() => new SettingsExternalizationController(ui));
    public SettingsSpatialController Spatial => ui.Controllers.GetOrCreate(() => new SettingsSpatialController(ui));
    public SettingsSpatialWizardController SpatialWizard => ui.Controllers.GetOrCreate(() => new SettingsSpatialWizardController(ui));
    public SettingsHeadphonesController Headphones => ui.Controllers.GetOrCreate(() => new SettingsHeadphonesController(ui));
    public SettingsHeadphonesBinauralController Binaural => ui.Controllers.GetOrCreate(() => new SettingsHeadphonesBinauralController(ui));
    public SettingsAutoEqBinauralController AutoEq => ui.Controllers.GetOrCreate(() => new SettingsAutoEqBinauralController(ui));
    public SettingsNeuralController Neural => ui.Controllers.GetOrCreate(() => new SettingsNeuralController(ui));
    public SettingsNeuralCacheController NeuralCache => ui.Controllers.GetOrCreate(() => new SettingsNeuralCacheController(ui));
    public SettingsNeuralModalsController NeuralModals => ui.Controllers.GetOrCreate(() => new SettingsNeuralModalsController(ui));
    public SettingsOnnxImportController OnnxImport => ui.Controllers.GetOrCreate(() => new SettingsOnnxImportController(ui));
    public SettingsProAudioController ProAudio => ui.Controllers.GetOrCreate(() => new SettingsProAudioController(ui));
    public SettingsVocalChainController VocalChain => ui.Controllers.GetOrCreate(() => new SettingsVocalChainController(ui));
    public SettingsScarlettController Scarlett => ui.Controllers.GetOrCreate(() => new SettingsScarlettController(ui));
    public SettingsDiagnosticsController Diagnostics => ui.Controllers.GetOrCreate(() => new SettingsDiagnosticsController(ui));
    public SettingsDiagnosticsCloudController DiagnosticsCloud => ui.Controllers.GetOrCreate(() => new SettingsDiagnosticsCloudController(ui));
    public SettingsFlightRecorderCardController FlightRecorder => ui.Controllers.GetOrCreate(() => new SettingsFlightRecorderCardController(ui));

    public bool IsNeuralUiAliveSafe() => SettingsNeuralCacheController.IsHostNeuralUiAlive(ui.Host);
    public void SyncNeuralRuntimeDiagnosticsSafe() => SettingsNeuralCacheController.SyncNeuralRuntimeDiagnostics(ui.Host, ui);
    public void StopCalibrationTonePlaybackSafe() => SettingsSpatialController.StopCalibrationTonePlayback(ui.Host);
}

/// <summary>Lazy typed registry for Live Diagnostic Bridge and UI Self-Audit controllers.</summary>
public sealed class DiagnosticsControllers(MainUiContext ui) {
    public LiveBridgeHostController Bridge => ui.Controllers.GetOrCreate(() => new LiveBridgeHostController(ui));
    public LiveBridgeUiInspector Inspector => ui.Controllers.GetOrCreate(() => new LiveBridgeUiInspector(ui));
    public LiveBridgeActionExecutor Actions => ui.Controllers.GetOrCreate(() => new LiveBridgeActionExecutor(ui));
    public LiveBridgeUiProbes Probes => ui.Controllers.GetOrCreate(() => new LiveBridgeUiProbes(ui));
    public SelfAuditController SelfAudit => ui.Controllers.GetOrCreate(() => new SelfAuditController(ui));
    public SelfAuditVisualChecks VisualChecks => ui.Controllers.GetOrCreate(() => new SelfAuditVisualChecks(ui));
}
