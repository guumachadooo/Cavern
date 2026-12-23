using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;

using Cavern.Format;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.State;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Language;
using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>
/// Central dependency and UI-lifecycle spine passed to modular CavernizeAndroid UI controllers.
/// Aggregates host activity references, reactive state stores, domain controller registries,
/// shared view/state bags, One UI 9 theme shortcuts, and lifecycle-safe UI marshaling helpers.
/// </summary>
public sealed class MainUiContext {
    AppStateStore stateStore;

    /// <summary>Initializes a new <see cref="MainUiContext"/> bound to <paramref name="host"/>.</summary>
    public MainUiContext(
        MainActivity host,
        Handler uiHandler = null,
        CancellationToken teardownToken = default,
        UiModalRunner modals = null,
        UiStateCoordinator uiState = null,
        AppStateStore stateStore = null,
        MainSessionState state = null,
        MainUiControllers controllers = null) {
        Host = host ?? throw new ArgumentNullException(nameof(host));
        Activity = host;
        AppContext = host.ApplicationContext ?? host;
        UiHandler = uiHandler ?? (Looper.MainLooper != null ? new Handler(Looper.MainLooper) : null);
        TeardownToken = teardownToken;
        Modals = modals ?? new UiModalRunner(host, UiHandler, teardownToken);
        UiState = uiState ?? new UiStateCoordinator();
        ShellState = new UiShellStateBag { uiHandler = UiHandler };
        State = state ?? new MainSessionState(ShellState, host);
        Controllers = controllers ?? new MainUiControllers();
        MusicRefs = new UiMusicViewRefs();
        SettingsRefs = new UiSettingsViewRefs();
        Shell = new ShellControllers(this);
        Media = new MediaControllers(this);
        Music = new MusicControllers(this);
        Sound = new SoundControllers(this);
        Neural = new NeuralControllers(this);
        Export = new ExportControllers(this);
        Settings = new SettingsControllers(this);
        Diag = new DiagnosticsControllers(this);
        this.stateStore = stateStore;
    }

    public MainActivity Host { get; }
    public Activity Activity { get; }
    public Context AppContext { get; }
    public Handler UiHandler { get; }
    public CancellationToken TeardownToken { get; }
    public UiModalRunner Modals { get; }
    public UiStateCoordinator UiState { get; }
    public MainSessionState State { get; }
    public MainUiControllers Controllers { get; }
    public UiShellStateBag ShellState { get; }
    public UiMusicViewRefs MusicRefs { get; }
    public UiSettingsViewRefs SettingsRefs { get; }

    // Typed domain controller registries
    public ShellControllers Shell { get; }
    public MediaControllers Media { get; }
    public MusicControllers Music { get; }
    public SoundControllers Sound { get; }
    public NeuralControllers Neural { get; }
    public ExportControllers Export { get; }
    public SettingsControllers Settings { get; }
    public DiagnosticsControllers Diag { get; }

    public AppStateStore StateStore {
        get => stateStore ?? PlaybackStateManager?.StateStore;
        set => stateStore = value;
    }

    // Core services/engines backed directly by ShellState for single-source-of-truth parity
    public AppSettingsStore Store { get => ShellState.store; set => ShellState.store = value; }
    public AndroidUpmixingSettings UpmixingSettings { get => ShellState.upmixingSettings; set => ShellState.upmixingSettings = value; }
    public AndroidRenderingSettings RenderingSettings { get => ShellState.renderingSettings; set => ShellState.renderingSettings = value; }
    public AndroidFFmpegRunner Ffmpeg { get => ShellState.ffmpeg; set => ShellState.ffmpeg = value; }
    public Cavernize.Logic.Models.Queue RenderQueue { get => ShellState.renderQueue; set => ShellState.renderQueue = value; }
    public ConversionEnvironment Environment { get => ShellState.environment; set => ShellState.environment = value; }
    public PostRenderReport Report { get => ShellState.report; set => ShellState.report = value; }
    public RealtimePlayerEngine PlayerEngine { get => ShellState.playerEngine; set => ShellState.playerEngine = value; }
    public AndroidAudioOutput AudioOutput { get => ShellState.audioOutput; set => ShellState.audioOutput = value; }
    public AudioDeviceProfileManager AudioDeviceProfileManager { get => ShellState.audioDeviceProfileManager; set => ShellState.audioDeviceProfileManager = value; }
    public UsbProAudioDeviceManager UsbProAudioManager { get => ShellState.usbProAudioManager; set => ShellState.usbProAudioManager = value; }
    public HeadTrackingManager HeadTrackingManager { get => ShellState.headTrackingManager; set => ShellState.headTrackingManager = value; }
    public PlaybackStateManager PlaybackStateManager { get => ShellState.playbackStateManager; set => ShellState.playbackStateManager = value; }
    public NativeOnnxRuntimeBridge NeuralRuntime { get => ShellState.neuralRuntime; set => ShellState.neuralRuntime = value; }
    public NeuralTrackCacheService NeuralTrackCache { get => ShellState.neuralTrackCache; set => ShellState.neuralTrackCache = value; }
    public NeuralPipelineOrchestrator NeuralOrchestrator { get => ShellState.neuralOrchestrator; set => ShellState.neuralOrchestrator = value; }
    public MediaPlaybackNotificationManager MediaNotification { get => ShellState.mediaNotification; set => ShellState.mediaNotification = value; }

    // One UI 9 shortcuts
    public AndroidStrings S => AndroidStrings.Active;
    public Color ColBg => OneUiTheme.BgScreen;
    public Color ColCard => OneUiTheme.SurfaceCard;
    public Color ColCardAlt => OneUiTheme.SurfaceElevated;
    public Color ColAccent => OneUiTheme.Primary;
    public Color ColCyan => OneUiTheme.PrimaryHigh;
    public Color ColCoral => OneUiTheme.CoralStart;
    public Color ColText => OneUiTheme.TextPrimary;
    public Color ColMuted => OneUiTheme.TextMuted;
    public Color ColDanger => OneUiTheme.FunctionalRedFill;

    /// <summary>True while the host activity is alive and UI teardown has not begun.</summary>
    public bool IsUiAlive =>
        !ShellState.uiDestroyed &&
        !State.UiDestroyed &&
        !TeardownToken.IsCancellationRequested &&
        Activity != null &&
        !Activity.IsFinishing &&
        !Activity.IsDestroyed;

    /// <summary>True while <see cref="UiState"/> is actively synchronizing view widgets.</summary>
    public bool IsCoordinatorUpdating => UiState.IsUpdatingFromCoordinator;

    /// <summary>Resolves the active track source list from the live engine or fallback snapshot.</summary>
    public IReadOnlyList<TrackSourceItem> TrackSourceItems =>
        ShellState.useLiveEngineSources && PlayerEngine != null
            ? PlayerEngine.SourceItems
            : ShellState.fallbackTrackSourceItems;

    /// <summary>Switches active track sources to live engine items.</summary>
    public void SetLiveTrackSourceItems() {
        ShellState.useLiveEngineSources = true;
        ShellState.fallbackTrackSourceItems = Array.Empty<TrackSourceItem>();
    }

    /// <summary>Switches active track sources to a fallback snapshot list.</summary>
    public void SetFallbackTrackSourceItems(IReadOnlyList<TrackSourceItem> items) {
        ShellState.useLiveEngineSources = false;
        ShellState.fallbackTrackSourceItems = items ?? Array.Empty<TrackSourceItem>();
    }

    /// <summary>Updates <see cref="MainActivity.LoadedFile"/> via the internal host setter.</summary>
    public void SetLoadedFile(AudioFile file) => Host.SetLoadedFileInternal(file);

    /// <summary>Binds <paramref name="store"/> to both <see cref="StateStore"/> and <see cref="UiState"/>.</summary>
    public void BindStateStore(AppStateStore store) {
        stateStore = store;
        UiState.BindAppStateStore(store);
    }

    /// <summary>Posts <paramref name="action"/> to the UI thread when the host is active.</summary>
    public void RunOnUiThreadSafe(Action action) => Modals.RunOnUiThreadSafe(action);

    /// <summary>Executes <paramref name="action"/> synchronously on the UI thread with bounded wait.</summary>
    public void RunOnUiThreadSync(Action action) => Modals.RunOnUiThreadSync(action);

    /// <summary>Executes <paramref name="action"/> synchronously on the UI thread with explicit timeout and cancellation.</summary>
    public void RunOnUiThreadSync(Action action, int timeoutMs, CancellationToken ct = default) =>
        Modals.RunOnUiThreadSync(action, timeoutMs, ct);

    /// <summary>Shows a One UI 9 styled modal message dialog guarded by <see cref="UiModalRunner.CanShowModals"/>.</summary>
    public Dialog ShowMessage(
        string title,
        string message,
        OneUiIconType? icon = null,
        Color? iconBadgeColor = null,
        string positiveText = null,
        Action onPositive = null,
        string negativeText = null,
        Action onNegative = null) =>
        Modals.ShowMessage(title, message, icon, iconBadgeColor, positiveText, onPositive, negativeText, onNegative);

    /// <summary>Prompts for confirmation before executing a destructive action.</summary>
    public void ConfirmDestructiveAction(string title, string message, Action onConfirmed, string confirmButtonText = null) =>
        Modals.ConfirmDestructiveAction(title, message, onConfirmed, confirmButtonText);

    /// <summary>Notifies <see cref="UiState"/> of dirty domains when the UI is still active.</summary>
    public void NotifyUiState(UiStateDomain domains, bool immediate = false) {
        if (ShellState.uiDestroyed || State.UiDestroyed || TeardownToken.IsCancellationRequested) {
            return;
        }
        UiState.NotifyChanged(domains, immediate);
    }
}
