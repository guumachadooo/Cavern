using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>
/// Holds shared activity-scoped UI, media, neural, TrueHD, and navigation session state
/// forwarded directly to <see cref="UiShellStateBag"/> to prevent split-brain state drift.
/// </summary>
public sealed class MainSessionState {
    readonly UiShellStateBag shellState;
    readonly MainActivity host;
    AudioFile fallbackLoadedFile;
    ExportFormat fallbackExportFormat;
    RenderTarget fallbackRenderTarget;

    /// <summary>Initializes a new <see cref="MainSessionState"/> backed by <paramref name="shellState"/> and optional <paramref name="host"/>.</summary>
    public MainSessionState(UiShellStateBag shellState = null, MainActivity host = null) {
        this.shellState = shellState ?? new UiShellStateBag();
        this.host = host;
    }

    public long PlaybackOwnerToken { get => shellState.playbackOwnerToken; set => shellState.playbackOwnerToken = value; }
    public bool PlaybackServiceBound { get => shellState.playbackServiceBound; set => shellState.playbackServiceBound = value; }
    public bool ManagedEventsAttached { get => shellState.managedEventsAttached; set => shellState.managedEventsAttached = value; }
    public bool IsOperationRunning { get => shellState.isOperationRunning; set => shellState.isOperationRunning = value; }

    public AudioFile LoadedFile {
        get => host != null ? host.LoadedFile : fallbackLoadedFile;
        set {
            if (host != null) {
                host.SetLoadedFileInternal(value);
            } else {
                fallbackLoadedFile = value;
            }
        }
    }
    public CavernizeTrack SelectedTrack { get => shellState.selectedTrack; set => shellState.selectedTrack = value; }
    public ExportFormat ExportFormat {
        get => host != null ? host.ExportFormat : fallbackExportFormat;
        set {
            if (host != null) {
                host.ExportFormat = value;
            } else {
                fallbackExportFormat = value;
            }
        }
    }
    public RenderTarget RenderTarget {
        get => host != null ? host.RenderTarget : fallbackRenderTarget;
        set {
            if (host != null) {
                host.RenderTarget = value;
            } else {
                fallbackRenderTarget = value;
            }
        }
    }
    public IReadOnlyList<TrackSourceItem> FallbackTrackSourceItems { get => shellState.fallbackTrackSourceItems; set => shellState.fallbackTrackSourceItems = value; }
    public bool UseLiveEngineSources { get => shellState.useLiveEngineSources; set => shellState.useLiveEngineSources = value; }
    public CancellationTokenSource ActiveCts { get => shellState.activeCts; set => shellState.activeCts = value; }
    public string LastRenderedFilePath { get => shellState.lastRenderedFilePath; set => shellState.lastRenderedFilePath = value; }

    public bool FileDetailsExpanded { get => shellState.fileDetailsExpanded; set => shellState.fileDetailsExpanded = value; }
    public string CurrentHeaderStatusText { get => shellState.currentHeaderStatusText; set => shellState.currentHeaderStatusText = value; }
    public string CurrentTrackSummaryText { get => shellState.currentTrackSummaryText; set => shellState.currentTrackSummaryText = value; }
    public double PendingSeekAfterLoadSeconds { get => shellState.pendingSeekAfterLoadSeconds; set => shellState.pendingSeekAfterLoadSeconds = value; }
    public string PreferredFormatVariantKey { get => shellState.preferredFormatVariantKey; set => shellState.preferredFormatVariantKey = value; }
    public AudioTierCategory? PreferredAudioCategory { get => shellState.preferredAudioCategory; set => shellState.preferredAudioCategory = value; }
    public int VariantSwitchGeneration { get => shellState.variantSwitchGeneration; set => shellState.variantSwitchGeneration = value; }
    public MediaArtworkMetadata CurrentMediaMeta { get => shellState.currentMediaMeta; set => shellState.currentMediaMeta = value; }
    public Android.Net.Uri CurrentMediaUri { get => shellState.currentMediaUri; set => shellState.currentMediaUri = value; }
    public List<SubtitleTrackInfo> DiscoveredSubtitles { get => shellState.discoveredSubtitles; set => shellState.discoveredSubtitles = value; }
    public string ActiveSubtitleTrackId { get => shellState.activeSubtitleTrackId; set => shellState.activeSubtitleTrackId = value; }
    public IReadOnlyList<SubtitleCue> ActiveSubtitleCues { get => shellState.activeSubtitleCues; set => shellState.activeSubtitleCues = value; }
    public Bitmap DefaultFallbackCover { get => shellState.defaultFallbackCover; set => shellState.defaultFallbackCover = value; }

    public UpdateCheckResult LatestUpdateInfo { get => shellState.latestUpdateInfo; set => shellState.latestUpdateInfo = value; }
    public FFmpegStatusResult LatestFFmpegStatus { get => shellState.latestFFmpegStatus; set => shellState.latestFFmpegStatus = value; }
    public TruehddStatusResult LatestTruehddStatus { get => shellState.latestTruehddStatus; set => shellState.latestTruehddStatus = value; }
    public OnnxRuntimeStatusResult LatestOnnxStatus { get => shellState.latestOnnxStatus; set => shellState.latestOnnxStatus = value; }
    public string DownloadedUpdateApkPath { get => shellState.downloadedUpdateApkPath; set => shellState.downloadedUpdateApkPath = value; }
    public string PendingInstallApkPath { get => shellState.pendingInstallApkPath; set => shellState.pendingInstallApkPath = value; }
    public bool IsUpdateDownloading { get => shellState.isUpdateDownloading; set => shellState.isUpdateDownloading = value; }
    public string PendingOnnxImportModelId { get => shellState.pendingOnnxImportModelId; set => shellState.pendingOnnxImportModelId = value; }
    public NeuralModelTask PendingCustomOnnxTask { get => shellState.pendingCustomOnnxTask; set => shellState.pendingCustomOnnxTask = value; }
    public bool PendingStandaloneCustomOnnxImport { get => shellState.pendingStandaloneCustomOnnxImport; set => shellState.pendingStandaloneCustomOnnxImport = value; }
    public UniversalLosslessTwinProvider ActiveLosslessTwin { get => shellState.activeLosslessTwin; set => shellState.activeLosslessTwin = value; }
    public CancellationTokenSource LosslessTwinCts { get => shellState.losslessTwinCts; set => shellState.losslessTwinCts = value; }
    public int LosslessTwinGeneration { get => shellState.losslessTwinGeneration; set => shellState.losslessTwinGeneration = value; }
    public string LastLgsrSyncedPath { get => shellState.lastLgsrSyncedPath; set => shellState.lastLgsrSyncedPath = value; }
    public int LastLgsrSyncedConfigHash { get => shellState.lastLgsrSyncedConfigHash; set => shellState.lastLgsrSyncedConfigHash = value; }
    public CancellationTokenSource NeuralPrepCts { get => shellState.neuralPrepCts; set => shellState.neuralPrepCts = value; }
    public int NeuralPrepGeneration { get => shellState.neuralPrepGeneration; set => shellState.neuralPrepGeneration = value; }
    public bool IsNeuralPrepRunning { get => shellState.isNeuralPrepRunning; set => shellState.isNeuralPrepRunning = value; }
    public NeuralPipelineGoal? ActiveNeuralPrepGoal { get => shellState.activeNeuralPrepGoal; set => shellState.activeNeuralPrepGoal = value; }
    public double NeuralPrepProgress { get => shellState.neuralPrepProgress; set => shellState.neuralPrepProgress = value; }
    public string NeuralPrepStatusText { get => shellState.neuralPrepStatusText; set => shellState.neuralPrepStatusText = value; }
    public int VocalDnaLoadGeneration { get => shellState.vocalDnaLoadGeneration; set => shellState.vocalDnaLoadGeneration = value; }

    public ExternalDecodedTrack DecodedTrueHDTrack { get => shellState.decodedTrueHDTrack; set => shellState.decodedTrueHDTrack = value; }
    public string ActiveTrueHDSessionDir { get => shellState.activeTrueHDSessionDir; set => shellState.activeTrueHDSessionDir = value; }
    public string ActiveFallbackSessionDir { get => shellState.activeFallbackSessionDir; set => shellState.activeFallbackSessionDir = value; }
    public HashSet<string> ProtectedQueuePaths => shellState.protectedQueuePaths;
    public CancellationTokenSource TruehdPrepareCts { get => shellState.truehdPrepareCts; set => shellState.truehdPrepareCts = value; }
    public int TruehdPrepareGeneration { get => shellState.truehdPrepareGeneration; set => shellState.truehdPrepareGeneration = value; }
    public bool IsPreparingTrueHD { get => shellState.isPreparingTrueHD; set => shellState.isPreparingTrueHD = value; }
    public bool SuppressAutoTrueHDPrepare { get => shellState.suppressAutoTrueHDPrepare; set => shellState.suppressAutoTrueHDPrepare = value; }
    public bool PendingAutoPlayAfterLoad { get => shellState.pendingAutoPlayAfterLoad; set => shellState.pendingAutoPlayAfterLoad = value; }

    public FrameLayout RootFrameHost { get => shellState.rootFrameHost; set => shellState.rootFrameHost = value; }
    public LinearLayout RootLayoutHost { get => shellState.rootLayoutHost; set => shellState.rootLayoutHost = value; }
    public LinearLayout WorkspaceChromeHost { get => shellState.workspaceChromeHost; set => shellState.workspaceChromeHost = value; }
    public View BottomScrimView { get => shellState.bottomScrimView; set => shellState.bottomScrimView = value; }
    public OneUiBackdropView BackdropView { get => shellState.backdropView; set => shellState.backdropView = value; }
    public OneUiFrostedCapsuleView NavFrostedHost { get => shellState.navFrostedHost; set => shellState.navFrostedHost = value; }
    public FrameLayout NavLayer { get => shellState.navLayer; set => shellState.navLayer = value; }
    public View SettingsUpdateDotCollapsed { get => shellState.settingsUpdateDotCollapsed; set => shellState.settingsUpdateDotCollapsed = value; }
    public bool IsBottomNavVisible { get => shellState.isBottomNavVisible; set => shellState.isBottomNavVisible = value; }
    public int NavVisAnimGen { get => shellState.navVisAnimGen; set => shellState.navVisAnimGen = value; }
    public int TabSwitchAnimGen { get => shellState.tabSwitchAnimGen; set => shellState.tabSwitchAnimGen = value; }
    public int WorkspaceChromeAnimGen { get => shellState.workspaceChromeAnimGen; set => shellState.workspaceChromeAnimGen = value; }
    public int InsetLeftPx { get => shellState.insetLeftPx; set => shellState.insetLeftPx = value; }
    public int InsetTopPx { get => shellState.insetTopPx; set => shellState.insetTopPx = value; }
    public int InsetRightPx { get => shellState.insetRightPx; set => shellState.insetRightPx = value; }
    public int InsetBarsBottomPx { get => shellState.insetBarsBottomPx; set => shellState.insetBarsBottomPx = value; }
    public int InsetImeBottomPx { get => shellState.insetImeBottomPx; set => shellState.insetImeBottomPx = value; }
    public Android.Window.IOnBackInvokedCallback PredictiveBackCallback { get => shellState.predictiveBackCallback; set => shellState.predictiveBackCallback = value; }
    public bool IsPredictiveBackRegistered { get => shellState.isPredictiveBackRegistered; set => shellState.isPredictiveBackRegistered = value; }
    public View TabIndicatorPill { get => shellState.tabIndicatorPill; set => shellState.tabIndicatorPill = value; }
    public LinearLayout[] TabPages { get => shellState.tabPages; set => shellState.tabPages = value; }
    public View[] TabContainers { get => shellState.tabContainers; set => shellState.tabContainers = value; }
    public LinearLayout[] TabCells { get => shellState.tabCells; set => shellState.tabCells = value; }
    public OneUiTabIconView[] TabIcons { get => shellState.tabIcons; set => shellState.tabIcons = value; }
    public TextView[] TabLabels { get => shellState.tabLabels; set => shellState.tabLabels = value; }
    public View SettingsUpdateDot { get => shellState.settingsUpdateDot; set => shellState.settingsUpdateDot = value; }
    public int ActiveTab { get => shellState.activeTab; set => shellState.activeTab = value; }
    public bool UiDestroyed { get => shellState.uiDestroyed; set => shellState.uiDestroyed = value; }
    public bool IsActivityResumed { get => shellState.isActivityResumed; set => shellState.isActivityResumed = value; }
    public bool IsRunningUiSelfAudit { get => shellState.isRunningUiSelfAudit; set => shellState.isRunningUiSelfAudit = value; }
    public int[] TouchHitLocBuf => shellState.touchHitLocBuf;
    public float LastRecordedTouchDownX { get => shellState.lastRecordedTouchDownX; set => shellState.lastRecordedTouchDownX = value; }
    public float LastRecordedTouchDownY { get => shellState.lastRecordedTouchDownY; set => shellState.lastRecordedTouchDownY = value; }
}
