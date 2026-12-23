using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Ui.Shell;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>
/// Activity-scoped shell, playback, media, neural, and window-inset state bag shared across
/// modular UI controllers without polluting <see cref="MainActivity"/> with fields.
/// </summary>
public sealed class UiShellStateBag {
    public AppSettingsStore store;
    public AndroidUpmixingSettings upmixingSettings;
    public AndroidRenderingSettings renderingSettings;
    public AndroidFFmpegRunner ffmpeg;
    public Cavernize.Logic.Models.Queue renderQueue;
    public ConversionEnvironment environment;
    public PostRenderReport report;
    public RealtimePlayerEngine playerEngine;
    public AndroidAudioOutput audioOutput;
    public AudioDeviceProfileManager audioDeviceProfileManager;
    public UsbProAudioDeviceManager usbProAudioManager;
    public HeadTrackingManager headTrackingManager;
    public PlaybackStateManager playbackStateManager;
    public MainEventWiringController.PlaybackServiceConnection playbackServiceConnection;
    public long playbackOwnerToken;
    public bool playbackServiceBound;
    public NativeOnnxRuntimeBridge neuralRuntime;
    public NeuralTrackCacheService neuralTrackCache;
    public NeuralPipelineOrchestrator neuralOrchestrator;

    public Action playerPlaybackCompletedHandler;
    public Action playerSourcesRebuiltHandler;
    public Action<AudioOutputDiagnostics> audioDiagnosticsUpdatedHandler;
    public Action<ProAudioDuplexDiagnostics> proAudioDiagnosticsUpdatedHandler;
    public Action<UsbProAudioDeviceSnapshot> usbDeviceStateChangedHandler;
    public Action mediaPlayRequestedHandler;
    public Action mediaPauseRequestedHandler;
    public Action mediaPlayPauseRequestedHandler;
    public Action mediaStopRequestedHandler;
    public Action mediaSkipPrevRequestedHandler;
    public Action mediaSkipNextRequestedHandler;
    public Action mediaRewind10RequestedHandler;
    public Action mediaForward10RequestedHandler;
    public Action<long> mediaSeekRequestedHandler;
    public Action headTrackingStatusChangedHandler;
    public Action<AudioDeviceRouteInfo, AudioDeviceProfileBinding, bool> audioDeviceRouteChangedHandler;
    public Action<bool> externalPlaybackStateChangedHandler;
    public Func<RetainedMediaSessionState, RetainedMediaSessionState, long, bool> retainedMediaSwappedHandler;
    public long lastSyncedMediaEpoch = -1;
    public bool managedEventsAttached;

    public CavernizeTrack selectedTrack;
    public IReadOnlyList<TrackSourceItem> fallbackTrackSourceItems = Array.Empty<TrackSourceItem>();
    public bool useLiveEngineSources;
    public volatile bool isOperationRunning;
    public CancellationTokenSource activeCts;
    public string lastRenderedFilePath;

    public readonly List<WorkspaceSourceBar> workspaceSourceBars = [];
    public bool fileDetailsExpanded;
    public string currentHeaderStatusText = "";
    public string currentTrackSummaryText = "";
    public double pendingSeekAfterLoadSeconds = -1;
    public string preferredFormatVariantKey = "";
    public AudioTierCategory? preferredAudioCategory;
    public int variantSwitchGeneration;
    public MediaPlaybackNotificationManager mediaNotification;
    public MediaArtworkMetadata currentMediaMeta;
    public Android.Net.Uri currentMediaUri;
    public List<SubtitleTrackInfo> discoveredSubtitles = [];
    public string activeSubtitleTrackId;
    public IReadOnlyList<SubtitleCue> activeSubtitleCues = [];
    public Bitmap defaultFallbackCover;

    public UpdateCheckResult latestUpdateInfo;
    public FFmpegStatusResult latestFFmpegStatus;
    public TruehddStatusResult latestTruehddStatus;
    public OnnxRuntimeStatusResult latestOnnxStatus;
    public string downloadedUpdateApkPath;
    public string pendingInstallApkPath;
    public bool isUpdateDownloading;
    public string pendingOnnxImportModelId = NeuralModelCatalog.DefaultStemModelId;
    public NeuralModelTask pendingCustomOnnxTask = NeuralModelTask.StemSeparation4;
    public bool pendingStandaloneCustomOnnxImport;
    public UniversalLosslessTwinProvider activeLosslessTwin;
    public CancellationTokenSource losslessTwinCts;
    public int losslessTwinGeneration;
    public string lastLgsrSyncedPath = "";
    public int lastLgsrSyncedConfigHash;
    public CancellationTokenSource neuralPrepCts;
    public int neuralPrepGeneration;
    public volatile bool isNeuralPrepRunning;
    public NeuralPipelineGoal? activeNeuralPrepGoal;
    public double neuralPrepProgress;
    public string neuralPrepStatusText = "";
    public int vocalDnaLoadGeneration;

    public ExternalDecodedTrack decodedTrueHDTrack;
    public string activeTrueHDSessionDir;
    public string activeFallbackSessionDir;
    public readonly HashSet<string> protectedQueuePaths = new(StringComparer.OrdinalIgnoreCase);
    public CancellationTokenSource truehdPrepareCts;
    public int truehdPrepareGeneration;
    public volatile bool isPreparingTrueHD;
    public volatile bool suppressAutoTrueHDPrepare;
    public volatile bool pendingAutoPlayAfterLoad;

    public FrameLayout rootFrameHost;
    public LinearLayout rootLayoutHost;
    public LinearLayout workspaceChromeHost;
    public View bottomScrimView;
    public OneUiBackdropView backdropView;
    public OneUiFrostedCapsuleView navFrostedHost;
    public FrameLayout navLayer;
    public View settingsUpdateDotCollapsed;
    public bool isBottomNavVisible = true;
    public int navVisAnimGen;
    public int tabSwitchAnimGen;
    public int workspaceChromeAnimGen;
    public int insetLeftPx;
    public int insetTopPx;
    public int insetRightPx;
    public int insetBarsBottomPx;
    public int insetImeBottomPx;
    public Android.Window.IOnBackInvokedCallback predictiveBackCallback;
    public bool isPredictiveBackRegistered;
    public View tabIndicatorPill;
    public LinearLayout[] tabPages;
    public View[] tabContainers;
    public LinearLayout[] tabCells;
    public OneUiTabIconView[] tabIcons;
    public TextView[] tabLabels;
    public View settingsUpdateDot;
    public int activeTab;
    public Handler uiHandler;
    public volatile bool uiDestroyed;
    public CancellationTokenSource uiTeardownCts;
    public volatile bool isActivityResumed;
    public volatile bool isRunningUiSelfAudit;
    public MainTouchAndSystemController.SystemVolumeBroadcastReceiver systemVolumeReceiver;
    public MainTouchAndSystemController.SystemVolumeContentObserver systemVolumeObserver;
    public FloatingRecorderController floatingRecorderOverlay;
    public readonly int[] touchHitLocBuf = new int[2];
    public float lastRecordedTouchDownX;
    public float lastRecordedTouchDownY;

    // Media loader locks & ownership tracking
    public readonly SemaphoreSlim variantSwapLock = PlaybackStateManager.SharedEngineSwapLock;
    public CancellationTokenSource activeVariantSwapCts;
    public readonly object trackResourceLock = new();
    public AudioFile engineOwnedFile;
    public ExternalDecodedTrack engineOwnedDecodedTrueHD;
    public string engineOwnedFallbackDir;
    public string engineOwnedTrueHDSession;
    public int queueResolveGeneration;
    public string lastLoudnessMeasuredPath = "";
    public CancellationTokenSource nextTrackLoudnessCts;

    // Studio W12 inline context refs
    public TextView studioW12ContextText;
    public LinearLayout studioW12KaraokeContainer;
    public Theme.OneUiSeekBar studioW12KaraokeBar;
}
