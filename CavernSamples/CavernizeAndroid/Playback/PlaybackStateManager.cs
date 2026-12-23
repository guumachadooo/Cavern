#nullable enable

using Android.Content;

using Cavernize.Logic.External;
using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.State;

using CavernizeAndroid.Audio;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Media handles and metadata retained across <see cref="MainActivity"/> destruction and recreation
/// while background playback or live mic monitoring remains active.
/// </summary>
public sealed record RetainedMediaSessionState(
    AudioFile? LoadedFile,
    CavernizeTrack? SelectedTrack,
    ExternalDecodedTrack? DecodedTrueHDTrack,
    string? ActiveTrueHDSessionDir,
    string? ActiveFallbackSessionDir,
    UniversalLosslessTwinProvider? ActiveLosslessTwin,
    MediaArtworkMetadata? CurrentMediaMeta,
    Android.Net.Uri? CurrentMediaUri);

/// <summary>
/// Process-scoped playback and audio-lifecycle coordinator surviving <see cref="MainActivity"/> recreation
/// and headless background playback.
/// Enforces acyclic lock ordering: <c>AppStateStore</c> -&gt; <c>stateGate</c> -&gt; <c>AndroidAudioOutput.lifecycleLock</c>.
/// </summary>
public sealed class PlaybackStateManager : IDisposable {
    static readonly object instanceLock = new();
    static PlaybackStateManager? sharedInstance;
    static Context? sharedAppContext;
    static int liveMicActiveFlag;

    readonly Context appContext;
    readonly SemaphoreSlim stateGate = new(1, 1);

    readonly Action headlessPlayHandler;
    readonly Action headlessPauseHandler;
    readonly Action headlessPlayPauseHandler;
    readonly Action headlessStopHandler;
    readonly Action headlessSkipPrevHandler;
    readonly Action headlessSkipNextHandler;
    readonly Action headlessRewind10Handler;
    readonly Action headlessForward10Handler;
    readonly Action<long> headlessSeekMsHandler;

    RealtimePlayerEngine? engine;
    AndroidAudioOutput? audioOutput;
    UsbProAudioDeviceManager? usbManager;
    HeadTrackingManager? headTracker;
    AudioDeviceProfileManager? deviceProfiles;
    MediaPlaybackNotificationManager? notificationManager;
    MediaPlaybackNotificationManager? subscribedHeadlessNotification;
    AppSettingsStore? settingsStore;
    HeadlessPlaybackBridgeHost? headlessBridgeHost;
    RetainedMediaSessionState? retainedMediaState;

    long currentOwnerToken;
    int activityDetachedFlag;
    int disposedFlag;
    volatile bool disposed;

    /// <summary>Raised when external system audio focus or becoming-noisy events pause or resume playback.</summary>
    public event Action<bool>? ExternalPlaybackStateChanged;

    PlaybackStateManager(Context appContext) {
        this.appContext = appContext;
        StateStore = new AppStateStore();
        FocusManager = new AudioFocusManager(
            appContext,
            onDuckGainChanged: gain => AudioOutput?.SetDuckGain(gain),
            onPlaybackPauseRequested: HandleFocusPauseRequested,
            onPlaybackResumeRequested: HandleFocusResumeRequested);
        NoisyReceiver = new BecomingNoisyReceiver(appContext, HandleBecomingNoisy);
        WakeLockController = new PartialWakeLockController(appContext);
        TrackLoads = new TrackLoadPipeline();
        headlessPlayHandler = () => _ = PlayFromBridge();
        headlessPauseHandler = () => _ = PauseFromBridge();
        headlessPlayPauseHandler = () => _ = TogglePlayPauseFromBridge();
        headlessStopHandler = () => _ = StopFromBridge();
        headlessSkipPrevHandler = () => {
            AppLogger.Info("AUDIO", "Headless SkipPrevious requested (queue UI detached); seeking to 0s.");
            _ = SeekFromBridge(0.0);
        };
        headlessSkipNextHandler = () => {
            AppLogger.Info("AUDIO", "Headless SkipNext requested (queue UI detached); seeking to 0s.");
            _ = SeekFromBridge(0.0);
        };
        headlessRewind10Handler = () => _ = SeekRelativeFromBridge(-10.0);
        headlessForward10Handler = () => _ = SeekRelativeFromBridge(10.0);
        headlessSeekMsHandler = ms => _ = SeekFromBridge(ms / 1000.0);
    }

    /// <summary>Returns the process-wide singleton <see cref="PlaybackStateManager"/> bound to <see cref="Context.ApplicationContext"/>.</summary>
    public static PlaybackStateManager GetOrCreate(Context context) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        Context appCtx = context.ApplicationContext ?? context;
        lock (instanceLock) {
            if (sharedInstance == null || sharedInstance.disposed || !ReferenceEquals(sharedAppContext, appCtx)) {
                sharedAppContext = appCtx;
                sharedInstance = new PlaybackStateManager(appCtx);
            }
            return sharedInstance;
        }
    }

    /// <summary>True while live microphone capture or loopback calibration requires microphone FGS privileges.</summary>
    public static bool IsMicrophoneCaptureActive => Volatile.Read(ref liveMicActiveFlag) != 0;

    /// <summary>True when active playback or live mic monitoring must survive Activity destruction.</summary>
    public bool ShouldPreserveEngineOnActivityDestroy {
        get {
            RealtimePlayerEngine? eng = Volatile.Read(ref engine);
            return eng?.IsPlaying == true || eng?.IsLiveMonitoringOrCalibrating == true;
        }
    }

    /// <summary>Reactive application state store owned by the process.</summary>
    public AppStateStore StateStore { get; }

    /// <summary>Android <see cref="Android.Media.AudioManager"/> focus lifecycle coordinator.</summary>
    public AudioFocusManager FocusManager { get; }

    /// <summary>Synchronous pre-reroute pause listener for <c>ACTION_AUDIO_BECOMING_NOISY</c>.</summary>
    public BecomingNoisyReceiver NoisyReceiver { get; }

    /// <summary>Reference-counted partial wakelock controller for playback and live monitoring.</summary>
    public PartialWakeLockController WakeLockController { get; }

    /// <summary>Serialized off-UI track-load cancellation pipeline.</summary>
    public TrackLoadPipeline TrackLoads { get; }

    /// <summary>Retained real-time spatial audio engine, if attached.</summary>
    public RealtimePlayerEngine? Engine => Volatile.Read(ref engine);

    /// <summary>Retained low-latency audio output sink, if attached.</summary>
    public AndroidAudioOutput? AudioOutput => Volatile.Read(ref audioOutput);

    /// <summary>Retained USB UAC2 / Scarlett device manager, if attached.</summary>
    public UsbProAudioDeviceManager? UsbManager => Volatile.Read(ref usbManager);

    /// <summary>Retained head-tracking manager, if attached.</summary>
    public HeadTrackingManager? HeadTracker => Volatile.Read(ref headTracker);

    /// <summary>Retained audio route and device profile manager, if attached.</summary>
    public AudioDeviceProfileManager? DeviceProfiles => Volatile.Read(ref deviceProfiles);

    /// <summary>Retained system MediaSession &amp; notification manager, if attached.</summary>
    public MediaPlaybackNotificationManager? NotificationManager => Volatile.Read(ref notificationManager);

    internal AppSettingsStore? SettingsStore => Volatile.Read(ref settingsStore);

    internal Context AppContext => appContext;

    /// <summary>True when the owning Activity has detached into headless background mode.</summary>
    public bool IsActivityDetached => Volatile.Read(ref activityDetachedFlag) != 0;

    /// <summary>True when <paramref name="ownerToken"/> matches the latest attached Activity owner token.</summary>
    public bool IsCurrentOwner(long ownerToken) =>
        ownerToken != 0 && ownerToken == Interlocked.Read(ref currentOwnerToken);

    /// <summary>Process-wide lock serializing engine track hot-swaps and teardown disposal across Activity instances.</summary>
    public static readonly SemaphoreSlim SharedEngineSwapLock = new(1, 1);

    readonly record struct DeferredTeardownEntry(
        RealtimePlayerEngine? BoundEngine,
        RetainedMediaSessionState State,
        Action? PostEngineCleanup);

    readonly object deferredTeardownLock = new();
    readonly List<DeferredTeardownEntry> deferredTeardownMedia = [];
    int deferredDrainScheduled;
    int pendingEngineTeardowns;
    long trackLoadEpoch;
    long engineMediaEpoch;

    /// <summary>True while one or more superseded <see cref="RealtimePlayerEngine"/> instances are still being disposed off-UI.</summary>
    public bool HasPendingEngineTeardown => Volatile.Read(ref pendingEngineTeardowns) > 0;

    /// <summary>Monotonic epoch incremented on track opens, resets, cancellations, engine replacement, and teardown.</summary>
    public long TrackLoadEpoch => Interlocked.Read(ref trackLoadEpoch);

    /// <summary>Monotonic epoch incremented on every track load, hot-swap commit, or retained engine teardown.</summary>
    public long EngineMediaEpoch => Interlocked.Read(ref engineMediaEpoch);

    /// <summary>Advances both track-load and media epochs, returning the new media epoch and the prior <paramref name="prevMediaEpoch"/>.</summary>
    public long AdvanceTrackLoadEpoch(out long prevMediaEpoch) {
        Interlocked.Increment(ref trackLoadEpoch);
        long newEpoch = Interlocked.Increment(ref engineMediaEpoch);
        prevMediaEpoch = newEpoch - 1;
        return newEpoch;
    }

    /// <summary>Advances both track-load and media epochs so any in-flight variant swap targeting the prior track aborts before touching the engine.</summary>
    public long AdvanceTrackLoadEpoch() => AdvanceTrackLoadEpoch(out _);

    /// <summary>Advances and returns the monotonic media epoch for the active retained engine.</summary>
    public long AdvanceEngineMediaEpoch() => Interlocked.Increment(ref engineMediaEpoch);

    /// <summary>Raised when a detached prior Activity completes a track variant hot-swap on the retained engine; passes (nextState, previousState, committedEpoch) and returns true when an active UI owner accepted handoff.</summary>
    public event Func<RetainedMediaSessionState, RetainedMediaSessionState?, long, bool>? RetainedMediaSwapped;

    bool TryEnterStateGate() {
        if (disposed) {
            return false;
        }
        try {
            stateGate.Wait();
            if (disposed) {
                ExitStateGate();
                return false;
            }
            return true;
        } catch (ObjectDisposedException) {
            return false;
        }
    }

    void ExitStateGate() {
        try {
            stateGate.Release();
        } catch (ObjectDisposedException) {
        }
    }

    bool IsDeferredEntryEligible(DeferredTeardownEntry entry) {
        if (Volatile.Read(ref pendingEngineTeardowns) > 0) {
            return false;
        }
        if (entry.BoundEngine == null) {
            return true;
        }
        return !ReferenceEquals(Volatile.Read(ref engine), entry.BoundEngine);
    }

    bool HasEligibleDeferredTeardown() {
        if (Volatile.Read(ref pendingEngineTeardowns) > 0) {
            return false;
        }
        lock (deferredTeardownLock) {
            for (int i = 0; i < deferredTeardownMedia.Count; i++) {
                if (IsDeferredEntryEligible(deferredTeardownMedia[i])) {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Queues detached media handles and optional <paramref name="postEngineCleanup"/> for off-UI disposal
    /// behind <see cref="SharedEngineSwapLock"/> strictly after any pending engine teardown completes.
    /// </summary>
    public void EnqueueDeferredMediaCleanup(RealtimePlayerEngine? boundEngine, RetainedMediaSessionState state, Action? postEngineCleanup = null) {
        if (state == null && postEngineCleanup == null) {
            return;
        }
        EnqueueDeferredTeardown(
            boundEngine,
            state ?? new RetainedMediaSessionState(null, null, null, null, null, null, null, null),
            postEngineCleanup);
    }

    void EnqueueDeferredTeardown(RealtimePlayerEngine? boundEngine, RetainedMediaSessionState state, Action? postEngineCleanup = null) {
        lock (deferredTeardownLock) {
            deferredTeardownMedia.Add(new DeferredTeardownEntry(boundEngine, state, postEngineCleanup));
        }
        ScheduleDeferredTeardownDrain();
    }

    void ScheduleDeferredTeardownDrain(SemaphoreSlim? effectiveLock = null) {
        if (!HasEligibleDeferredTeardown() || Interlocked.CompareExchange(ref deferredDrainScheduled, 1, 0) != 0) {
            return;
        }
        SemaphoreSlim targetLock = effectiveLock ?? SharedEngineSwapLock;
        _ = Task.Run(() => {
            try {
                while (true) {
                    bool lockAcquired = false;
                    try {
                        targetLock.Wait();
                        lockAcquired = true;
                        List<DeferredTeardownEntry>? extra = DrainDeferredTeardown();
                        if (extra != null) {
                            foreach (DeferredTeardownEntry stale in extra) {
                                DisposeDeferredEntry(stale);
                            }
                        }
                    } catch {
                        // Ignore teardown disposal errors
                    } finally {
                        if (lockAcquired) {
                            try { targetLock.Release(); } catch { }
                        }
                    }
                    Volatile.Write(ref deferredDrainScheduled, 0);
                    if (!HasEligibleDeferredTeardown()) {
                        break;
                    }
                    if (Interlocked.CompareExchange(ref deferredDrainScheduled, 1, 0) != 0) {
                        break;
                    }
                }
            } catch {
                Volatile.Write(ref deferredDrainScheduled, 0);
            }
        });
    }

    List<DeferredTeardownEntry>? DrainDeferredTeardown() {
        if (Volatile.Read(ref pendingEngineTeardowns) > 0) {
            return null;
        }
        lock (deferredTeardownLock) {
            if (deferredTeardownMedia.Count == 0) {
                return null;
            }
            List<DeferredTeardownEntry>? drained = null;
            for (int i = deferredTeardownMedia.Count - 1; i >= 0; i--) {
                DeferredTeardownEntry entry = deferredTeardownMedia[i];
                if (IsDeferredEntryEligible(entry)) {
                    (drained ??= []).Add(entry);
                    deferredTeardownMedia.RemoveAt(i);
                }
            }
            return drained;
        }
    }

    static void DisposeDeferredEntry(DeferredTeardownEntry entry, RetainedMediaSessionState? alreadyDisposed = null) {
        if (alreadyDisposed == null) {
            DisposeRetainedMedia(entry.State);
        } else {
            RetainedMediaSessionState s = entry.State;
            RetainedMediaSessionState dedup = new(
                ReferenceEquals(s.LoadedFile, alreadyDisposed.LoadedFile) ? null : s.LoadedFile,
                s.SelectedTrack,
                ReferenceEquals(s.DecodedTrueHDTrack, alreadyDisposed.DecodedTrueHDTrack) ? null : s.DecodedTrueHDTrack,
                string.Equals(s.ActiveTrueHDSessionDir, alreadyDisposed.ActiveTrueHDSessionDir, StringComparison.Ordinal) ? null : s.ActiveTrueHDSessionDir,
                string.Equals(s.ActiveFallbackSessionDir, alreadyDisposed.ActiveFallbackSessionDir, StringComparison.Ordinal) ? null : s.ActiveFallbackSessionDir,
                ReferenceEquals(s.ActiveLosslessTwin, alreadyDisposed.ActiveLosslessTwin) ? null : s.ActiveLosslessTwin,
                ReferenceEquals(s.CurrentMediaMeta, alreadyDisposed.CurrentMediaMeta) ? null : s.CurrentMediaMeta,
                s.CurrentMediaUri);
            DisposeRetainedMedia(dedup);
        }
        if (entry.PostEngineCleanup != null) {
            try {
                entry.PostEngineCleanup();
            } catch {
                // Ignore post-engine cleanup errors
            }
        }
    }

    void OffloadTeardownMedia(SemaphoreSlim effectiveLock, RealtimePlayerEngine? eng, RetainedMediaSessionState? mediaToDispose) {
        bool decrementsPending = eng != null;
        if (!decrementsPending && mediaToDispose == null && !HasEligibleDeferredTeardown()) {
            return;
        }
        bool taskQueued = false;
        try {
            _ = Task.Run(() => {
                bool lockAcquired = false;
                try {
                    effectiveLock.Wait();
                    lockAcquired = true;
                    DisposeEngineAndRetainedMedia(eng, mediaToDispose);
                    if (decrementsPending) {
                        decrementsPending = false;
                        Interlocked.Decrement(ref pendingEngineTeardowns);
                    }
                    List<DeferredTeardownEntry>? extra = DrainDeferredTeardown();
                    if (extra != null) {
                        foreach (DeferredTeardownEntry stale in extra) {
                            DisposeDeferredEntry(stale, mediaToDispose);
                        }
                    }
                } catch {
                    // Ignore teardown disposal errors
                } finally {
                    if (decrementsPending) {
                        Interlocked.Decrement(ref pendingEngineTeardowns);
                    }
                    if (lockAcquired) {
                        try { effectiveLock.Release(); } catch { }
                    }
                    if (HasEligibleDeferredTeardown()) {
                        ScheduleDeferredTeardownDrain(effectiveLock);
                    }
                }
            });
            taskQueued = true;
        } catch {
            // Ignore task scheduling errors; pendingEngineTeardowns is decremented in finally
        } finally {
            if (!taskQueued && decrementsPending) {
                Interlocked.Decrement(ref pendingEngineTeardowns);
            }
        }
    }

    /// <summary>
    /// Atomically commits <paramref name="nextState"/> right after <c>HotSwapTrackSeamless</c> while holding <see cref="SharedEngineSwapLock"/>.
    /// If the engine was torn down or <see cref="TrackLoadEpoch"/> advanced concurrently, queues <paramref name="nextState"/> for post-engine disposal behind <see cref="SharedEngineSwapLock"/>.
    /// </summary>
    public bool CommitHotSwapStateLocked(
        RealtimePlayerEngine expectedEngine,
        RetainedMediaSessionState nextState,
        long expectedTrackLoadEpoch,
        out long committedEpoch,
        out RetainedMediaSessionState? previousState) =>
        CommitHotSwapStateLocked(
            expectedEngine, nextState, expectedTrackLoadEpoch,
            out committedEpoch, out previousState,
            postEngineTwinCleanup: null, out _);

    /// <summary>
    /// Atomically commits <paramref name="nextState"/> right after <c>HotSwapTrackSeamless</c> while holding <see cref="SharedEngineSwapLock"/>.
    /// When rejected, queues non-UI media handles (and optional <paramref name="postEngineTwinCleanup"/>) so they are disposed ONLY after <paramref name="expectedEngine"/> is torn down.
    /// </summary>
    public bool CommitHotSwapStateLocked(
        RealtimePlayerEngine expectedEngine,
        RetainedMediaSessionState nextState,
        long expectedTrackLoadEpoch,
        out long committedEpoch,
        out RetainedMediaSessionState? previousState,
        Action? postEngineTwinCleanup,
        out bool deferredToEngineTeardown) {
        previousState = null;
        deferredToEngineTeardown = false;
        if (expectedEngine == null || nextState == null) {
            committedEpoch = Interlocked.Read(ref engineMediaEpoch);
            return false;
        }
        RetainedMediaSessionState BuildDeferredState() => new(
            nextState.LoadedFile,
            nextState.SelectedTrack,
            nextState.DecodedTrueHDTrack,
            nextState.ActiveTrueHDSessionDir,
            nextState.ActiveFallbackSessionDir,
            postEngineTwinCleanup == null ? nextState.ActiveLosslessTwin : null,
            CurrentMediaMeta: null,
            nextState.CurrentMediaUri);
        if (!TryEnterStateGate()) {
            EnqueueDeferredTeardown(expectedEngine, BuildDeferredState(), postEngineTwinCleanup);
            deferredToEngineTeardown = true;
            committedEpoch = Interlocked.Read(ref engineMediaEpoch);
            return false;
        }
        try {
            if (disposed || engine == null || !ReferenceEquals(engine, expectedEngine) ||
                Interlocked.Read(ref trackLoadEpoch) != expectedTrackLoadEpoch) {
                EnqueueDeferredTeardown(expectedEngine, BuildDeferredState(), postEngineTwinCleanup);
                deferredToEngineTeardown = true;
                committedEpoch = Interlocked.Read(ref engineMediaEpoch);
                return false;
            }
            previousState = retainedMediaState;
            retainedMediaState = nextState;
            committedEpoch = Interlocked.Increment(ref engineMediaEpoch);
            return true;
        } finally {
            ExitStateGate();
        }
    }

    /// <summary>Notifies the active UI owner of an externally committed hot-swap at <paramref name="committedEpoch"/>.</summary>
    public bool NotifyExternalMediaSwapped(RetainedMediaSessionState nextState, RetainedMediaSessionState? previousState, long committedEpoch) {
        if (disposed || nextState == null) {
            return false;
        }
        bool notified = false;
        Func<RetainedMediaSessionState, RetainedMediaSessionState?, long, bool>? handler = RetainedMediaSwapped;
        if (handler != null) {
            foreach (Delegate d in handler.GetInvocationList()) {
                try {
                    if (d is Func<RetainedMediaSessionState, RetainedMediaSessionState?, long, bool> fn && fn(nextState, previousState, committedEpoch)) {
                        notified = true;
                    }
                } catch { /* Ignore detached subscriber errors */ }
            }
        }
        return notified;
    }

    /// <summary>Persists active media handles/metadata for restoration across Activity recreation.</summary>
    public bool SaveRetainedMediaState(RetainedMediaSessionState? state, long ownerToken = 0) =>
        SaveRetainedMediaState(state, ownerToken, expectedEpoch: -1L, out _);

    /// <summary>Persists active media handles/metadata with optional optimistic <paramref name="expectedEpoch"/> check to prevent stale teardown overwrites.</summary>
    public bool SaveRetainedMediaState(RetainedMediaSessionState? state, long ownerToken, long expectedEpoch, out long resultingEpoch) {
        resultingEpoch = Interlocked.Read(ref engineMediaEpoch);
        if (!TryEnterStateGate()) {
            return false;
        }
        try {
            if (engine == null) {
                return false;
            }
            if (ownerToken != 0 && ownerToken != Interlocked.Read(ref currentOwnerToken)) {
                return false;
            }
            long curEpoch = Interlocked.Read(ref engineMediaEpoch);
            if (expectedEpoch >= 0 && curEpoch != expectedEpoch) {
                resultingEpoch = curEpoch;
                return false;
            }
            bool mediaChanged = !ReferenceEquals(retainedMediaState?.LoadedFile, state?.LoadedFile) ||
                !ReferenceEquals(retainedMediaState?.DecodedTrueHDTrack, state?.DecodedTrueHDTrack) ||
                !ReferenceEquals(retainedMediaState?.SelectedTrack, state?.SelectedTrack);
            retainedMediaState = state;
            resultingEpoch = mediaChanged ? Interlocked.Increment(ref engineMediaEpoch) : curEpoch;
            return true;
        } finally {
            ExitStateGate();
        }
    }

    /// <summary>Attempts to retrieve retained media handles/metadata saved before Activity teardown.</summary>
    public bool TryGetRetainedMediaState(out RetainedMediaSessionState? state) =>
        TryGetRetainedMediaState(out state, out _);

    /// <summary>Atomically retrieves retained media handles/metadata together with the current media epoch.</summary>
    public bool TryGetRetainedMediaState(out RetainedMediaSessionState? state, out long mediaEpoch) {
        if (!TryEnterStateGate()) {
            state = null;
            mediaEpoch = Interlocked.Read(ref engineMediaEpoch);
            return false;
        }
        try {
            state = retainedMediaState;
            mediaEpoch = Interlocked.Read(ref engineMediaEpoch);
            return state != null;
        } finally {
            ExitStateGate();
        }
    }

    /// <summary>Attaches live audio/engine components so they can be retained across Activity teardown and returns a monotonic owner token.</summary>
    public long AttachManagedComponents(
        RealtimePlayerEngine engine,
        AndroidAudioOutput output,
        UsbProAudioDeviceManager usb,
        HeadTrackingManager headTracker,
        AudioDeviceProfileManager devProfiles,
        MediaPlaybackNotificationManager notification,
        AppSettingsStore settings) {
        if (disposed) {
            return 0L;
        }
        long token;
        RealtimePlayerEngine? obsoleteEngine = null;
        AndroidAudioOutput? obsoleteOutput = null;
        UsbProAudioDeviceManager? obsoleteUsb = null;
        HeadTrackingManager? obsoleteHt = null;
        AudioDeviceProfileManager? obsoleteDevProf = null;
        MediaPlaybackNotificationManager? obsoleteNotif = null;
        RetainedMediaSessionState? obsoleteRetained = null;
        if (!TryEnterStateGate()) {
            return 0L;
        }
        try {
            token = Interlocked.Increment(ref currentOwnerToken);
            UnsubscribeHeadlessNotificationHandlersLocked();
            obsoleteOutput = audioOutput != null && !ReferenceEquals(audioOutput, output) ? audioOutput : null;
            obsoleteUsb = usbManager != null && !ReferenceEquals(usbManager, usb) ? usbManager : null;
            obsoleteHt = this.headTracker != null && !ReferenceEquals(this.headTracker, headTracker) ? this.headTracker : null;
            obsoleteDevProf = deviceProfiles != null && !ReferenceEquals(deviceProfiles, devProfiles) ? deviceProfiles : null;
            obsoleteNotif = notificationManager != null && !ReferenceEquals(notificationManager, notification) ? notificationManager : null;
            if (this.engine != null && !ReferenceEquals(this.engine, engine)) {
                obsoleteEngine = this.engine;
                obsoleteRetained = retainedMediaState;
                retainedMediaState = null;
                Interlocked.Increment(ref pendingEngineTeardowns);
                Interlocked.Increment(ref trackLoadEpoch);
                Interlocked.Increment(ref engineMediaEpoch);
            }
            Volatile.Write(ref this.engine, engine);
            Volatile.Write(ref audioOutput, output);
            Volatile.Write(ref usbManager, usb);
            Volatile.Write(ref this.headTracker, headTracker);
            Volatile.Write(ref deviceProfiles, devProfiles);
            Volatile.Write(ref notificationManager, notification);
            Volatile.Write(ref settingsStore, settings);
            Volatile.Write(ref activityDetachedFlag, 0);
        } finally {
            ExitStateGate();
        }
        try {
            DisposeSafe(obsoleteNotif);
            DisposeSafe(obsoleteHt);
            DisposeSafe(obsoleteDevProf);
            DisposeSafe(obsoleteOutput);
            DisposeSafe(obsoleteUsb);
            if (obsoleteEngine != null) {
                try { obsoleteEngine.CancelMicVoiceprintCalibration(); } catch { }
            }
        } finally {
            OffloadTeardownMedia(SharedEngineSwapLock, obsoleteEngine, obsoleteRetained);
        }

        if (output != null) {
            output.SetDuckGain(FocusManager.CurrentDuckGain);
        }
        bool liveMic = engine?.IsLiveMonitoringOrCalibrating == true;
        NotifyLiveMicActive(liveMic);
        if (engine?.IsPlaying == true) {
            WakeLockController.Acquire(WakeLockLeaseKind.Playback);
            NoisyReceiver.Register();
        }
        return token;
    }

    /// <summary>Attempts to retrieve currently retained engine/audio components after Activity recreation.</summary>
    public bool TryGetRetainedComponents(
        out RealtimePlayerEngine? engine,
        out AndroidAudioOutput? output,
        out UsbProAudioDeviceManager? usb,
        out HeadTrackingManager? headTracker,
        out AudioDeviceProfileManager? devProfiles,
        out MediaPlaybackNotificationManager? notification) {
        if (!TryEnterStateGate()) {
            engine = null;
            output = null;
            usb = null;
            headTracker = null;
            devProfiles = null;
            notification = null;
            return false;
        }
        try {
            engine = this.engine;
            output = audioOutput;
            usb = usbManager;
            headTracker = this.headTracker;
            devProfiles = deviceProfiles;
            notification = notificationManager;
            return engine != null || output != null;
        } finally {
            ExitStateGate();
        }
    }

    /// <summary>Updates wakelock/noisy-receiver leases and dispatches a <see cref="PlaybackStateSlice"/> update.</summary>
    public void NotifyPlaybackStateChanged(
        bool isPlaying,
        double posSec,
        double durSec,
        string? trackUri = null,
        string? title = null,
        string? route = null,
        int sampleRate = 48000,
        bool hasSession = true) {
        if (disposed) {
            return;
        }
        if (isPlaying) {
            WakeLockController.Acquire(WakeLockLeaseKind.Playback);
            NoisyReceiver.Register();
        } else {
            WakeLockController.Release(WakeLockLeaseKind.Playback);
            NoisyReceiver.Unregister();
        }

        string? resolvedRoute = !string.IsNullOrWhiteSpace(route)
            ? route
            : DeviceProfiles?.CurrentDevice?.DisplayName;
        int resolvedSampleRate = sampleRate >= 8000
            ? sampleRate
            : Math.Max(44100, AudioOutput?.Diagnostics.SampleRate ?? 48000);

        DispatchStateSafely(prev => prev with {
            Playback = prev.Playback with {
                IsPlaying = isPlaying,
                PositionSeconds = double.IsFinite(posSec) ? Math.Max(0.0, posSec) : prev.Playback.PositionSeconds,
                DurationSeconds = double.IsFinite(durSec) ? Math.Max(0.0, durSec) : prev.Playback.DurationSeconds,
                ActiveTrackUri = trackUri ?? prev.Playback.ActiveTrackUri,
                ActiveTrackTitle = title ?? prev.Playback.ActiveTrackTitle,
                AudioRoute = !string.IsNullOrWhiteSpace(resolvedRoute) ? resolvedRoute! : prev.Playback.AudioRoute,
                SampleRate = resolvedSampleRate,
                HasActiveSession = hasSession
            }
        });
    }

    /// <summary>Requests focus, registers noisy/wakelock leases, and updates playback state before foreground UI playback starts.</summary>
    public bool PrepareForPlaybackStart(
        double posSec,
        double durSec,
        string? trackUri = null,
        string? title = null,
        string? route = null,
        int sampleRate = 48000) {
        if (disposed) {
            return false;
        }
        if (!FocusManager.RequestFocus()) {
            return false;
        }
        NoisyReceiver.Register();
        WakeLockController.Acquire(WakeLockLeaseKind.Playback);
        NotifyPlaybackStateChanged(true, posSec, durSec, trackUri, title, route, sampleRate, hasSession: true);
        return true;
    }

    /// <summary>Clears transient focus auto-resume, releases playback wakelock, and updates paused playback state.</summary>
    public void NotifyUserPaused(
        double posSec,
        double durSec,
        string? trackUri = null,
        string? title = null,
        string? route = null,
        int sampleRate = 48000) {
        if (disposed) {
            return;
        }
        FocusManager.NotifyUserPaused();
        WakeLockController.Release(WakeLockLeaseKind.Playback);
        NotifyPlaybackStateChanged(false, posSec, durSec, trackUri, title, route, sampleRate, hasSession: true);
    }

    /// <summary>Abandons focus, unregisters noisy receiver, releases playback wakelock, and clears the active session.</summary>
    public void NotifyPlaybackStopped(
        double durSec = 0,
        string? route = null,
        int sampleRate = 48000) {
        if (disposed) {
            return;
        }
        FocusManager.AbandonFocus();
        NoisyReceiver.Unregister();
        WakeLockController.Release(WakeLockLeaseKind.Playback);
        NotifyPlaybackStateChanged(false, 0.0, durSec, null, null, route, sampleRate, hasSession: false);
    }

    /// <summary>Cancels active voiceprint/RTT calibrations, stops studio performance recording, and disables live mic monitoring.</summary>
    public void StopLiveMicAndCalibrations() {
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        if (eng != null) {
            try { eng.CancelMicVoiceprintCalibration(); } catch { }
            try { eng.LiveMicBridge?.CancelRoundTripCalibration(); } catch { }
            try { eng.LiveMicBridge?.StopPerformanceRecording(); } catch { }
        }
        if (output != null) {
            try { output.EnsureStudioRecordingCapture(false); } catch { }
            try {
                ProAudioDuplexConfig cfg = output.ProAudioConfig;
                if (cfg != null && cfg.LiveMicEnabled) {
                    ProAudioDuplexConfig next = cfg.Sanitize();
                    next.LiveMicEnabled = false;
                    output.ApplyProAudioConfig(next);
                }
            } catch { }
        }
    }

    /// <summary>Updates static microphone capture state for FGS type resolution and wakelock leases.</summary>
    public void NotifyLiveMicActive(bool active) {
        bool wasActive = Interlocked.Exchange(ref liveMicActiveFlag, active ? 1 : 0) != 0;
        if (disposed) {
            return;
        }
        if (active) {
            if (!wasActive) {
                FocusManager.RequestFocus();
                NoisyReceiver.Register();
                WakeLockController.Acquire(WakeLockLeaseKind.LiveMonitor);
                NotificationManager?.RefreshForegroundServiceTypeForMic(true);
            } else {
                WakeLockController.Acquire(WakeLockLeaseKind.LiveMonitor);
            }
        } else {
            WakeLockController.Release(WakeLockLeaseKind.LiveMonitor);
            if (wasActive) {
                NotificationManager?.RefreshForegroundServiceTypeForMic(false);
                if (Engine?.IsPlaying != true) {
                    NoisyReceiver.Unregister();
                    FocusManager.AbandonFocus();
                }
            }
        }
    }

    /// <summary>Transitions live playback and bridge host cleanly into headless background mode when Activity finishes.</summary>
    public void OnActivityDetachedForBackground() =>
        OnActivityDetachedForBackground(Interlocked.Read(ref currentOwnerToken));

    /// <summary>Transitions live playback, notification handlers, and bridge host into headless background mode if <paramref name="ownerToken"/> is current.</summary>
    public bool OnActivityDetachedForBackground(long ownerToken) {
        if (!TryEnterStateGate()) {
            return false;
        }
        try {
            if (ownerToken != Interlocked.Read(ref currentOwnerToken)) {
                return false;
            }
            Volatile.Write(ref activityDetachedFlag, 1);
            SubscribeHeadlessNotificationHandlersLocked();
        } finally {
            ExitStateGate();
        }
        if (LiveDiagnosticBridgeService.TryGetHostInternal() == null) {
            headlessBridgeHost ??= new HeadlessPlaybackBridgeHost(this);
            LiveDiagnosticBridgeService.RegisterAppHost(headlessBridgeHost);
        }
        RealtimePlayerEngine? eng = Engine;
        if (eng?.IsPlaying == true) {
            WakeLockController.Acquire(WakeLockLeaseKind.Playback);
            NoisyReceiver.Register();
        }
        NotifyLiveMicActive(eng?.IsLiveMonitoringOrCalibrating == true);
        return true;
    }

    /// <summary>Tears down and disposes all retained playback components and releases focus/wakelock leases.</summary>
    public void ReleaseRetainedComponents() =>
        ReleaseRetainedComponentsCore(ownerToken: 0L, forceRelease: true, variantSwapLock: null);

    /// <summary>Tears down and disposes retained playback components only if <paramref name="ownerToken"/> matches the current owner.</summary>
    public bool ReleaseRetainedComponents(long ownerToken) =>
        ReleaseRetainedComponents(ownerToken, variantSwapLock: null);

    /// <summary>
    /// Tears down retained playback components when <paramref name="ownerToken"/> matches the current owner,
    /// optionally offloading engine and retained media disposal onto a background thread behind <paramref name="variantSwapLock"/>.
    /// </summary>
    public bool ReleaseRetainedComponents(long ownerToken, SemaphoreSlim? variantSwapLock) =>
        ReleaseRetainedComponentsCore(ownerToken, forceRelease: false, variantSwapLock);

    bool ReleaseRetainedComponentsCore(long ownerToken, bool forceRelease, SemaphoreSlim? variantSwapLock) {
        RealtimePlayerEngine? eng;
        AndroidAudioOutput? output;
        UsbProAudioDeviceManager? usb;
        HeadTrackingManager? ht;
        AudioDeviceProfileManager? devProf;
        MediaPlaybackNotificationManager? notif;
        HeadlessPlaybackBridgeHost? bridge;
        RetainedMediaSessionState? mediaToDispose;

        try {
            stateGate.Wait();
        } catch (ObjectDisposedException) {
            return false;
        }
        try {
            if (!forceRelease && ownerToken != Interlocked.Read(ref currentOwnerToken)) {
                return false;
            }
            Interlocked.Increment(ref currentOwnerToken);
            Interlocked.Increment(ref trackLoadEpoch);
            Interlocked.Increment(ref engineMediaEpoch);
            UnsubscribeHeadlessNotificationHandlersLocked();
            eng = engine;
            output = audioOutput;
            usb = usbManager;
            ht = headTracker;
            devProf = deviceProfiles;
            notif = notificationManager;
            bridge = headlessBridgeHost;
            mediaToDispose = retainedMediaState;

            if (eng != null) {
                Interlocked.Increment(ref pendingEngineTeardowns);
            }
            Volatile.Write(ref engine, null);
            audioOutput = null;
            usbManager = null;
            headTracker = null;
            deviceProfiles = null;
            notificationManager = null;
            settingsStore = null;
            headlessBridgeHost = null;
            retainedMediaState = null;
            Volatile.Write(ref activityDetachedFlag, 0);
        } finally {
            ExitStateGate();
        }

        SemaphoreSlim effectiveLock = variantSwapLock ?? SharedEngineSwapLock;
        try {
            Interlocked.Exchange(ref liveMicActiveFlag, 0);
            TrackLoads.CancelActiveLoad();
            NoisyReceiver.Unregister();
            FocusManager.AbandonFocus();
            WakeLockController.ReleaseAll();

            if (bridge != null) {
                LiveDiagnosticBridgeService.UnregisterAppHost(bridge);
            }

            DisposeSafe(notif);
            DisposeSafe(ht);
            DisposeSafe(devProf);
            DisposeSafe(output);
            DisposeSafe(usb);
            try { eng?.CancelMicVoiceprintCalibration(); } catch { }
        } finally {
            OffloadTeardownMedia(effectiveLock, eng, mediaToDispose);
        }

        NotifyPlaybackStateChanged(false, 0.0, 0.0, hasSession: false);
        return true;
    }

    static void DisposeEngineAndRetainedMedia(RealtimePlayerEngine? eng, RetainedMediaSessionState? mediaToDispose) {
        DisposeSafe(eng);
        DisposeRetainedMedia(mediaToDispose);
    }

    static void DisposeRetainedMedia(RetainedMediaSessionState? mediaToDispose) {
        if (mediaToDispose != null) {
            DisposeSafe(mediaToDispose.DecodedTrueHDTrack);
            DisposeSafe(mediaToDispose.LoadedFile);
            DisposeSafe(mediaToDispose.ActiveLosslessTwin);
            Android.Graphics.Bitmap? art = mediaToDispose.CurrentMediaMeta?.ArtworkBitmap;
            if (art != null) {
                try {
                    if (art.Handle != IntPtr.Zero && !art.IsRecycled) {
                        art.Dispose();
                    }
                } catch {
                    // Ignore teardown bitmap disposal errors
                }
                mediaToDispose.CurrentMediaMeta!.ArtworkBitmap = null;
            }
            if (!string.IsNullOrEmpty(mediaToDispose.ActiveTrueHDSessionDir)) {
                try {
                    TrueHDDecoderService.CleanupWorkDirectory(mediaToDispose.ActiveTrueHDSessionDir);
                } catch {
                    // Ignore
                }
            }
            if (!string.IsNullOrEmpty(mediaToDispose.ActiveFallbackSessionDir)) {
                try {
                    TrueHDDecoderService.CleanupWorkDirectory(mediaToDispose.ActiveFallbackSessionDir);
                } catch {
                    // Ignore
                }
            }
        }
    }

    void SubscribeHeadlessNotificationHandlersLocked() {
        MediaPlaybackNotificationManager? notif = notificationManager;
        if (notif == null || ReferenceEquals(subscribedHeadlessNotification, notif)) {
            return;
        }
        UnsubscribeHeadlessNotificationHandlersLocked();
        notif.PlayRequested += headlessPlayHandler;
        notif.PauseRequested += headlessPauseHandler;
        notif.PlayPauseRequested += headlessPlayPauseHandler;
        notif.StopRequested += headlessStopHandler;
        notif.SkipPreviousRequested += headlessSkipPrevHandler;
        notif.SkipNextRequested += headlessSkipNextHandler;
        notif.Rewind10Requested += headlessRewind10Handler;
        notif.Forward10Requested += headlessForward10Handler;
        notif.SeekRequestedMs += headlessSeekMsHandler;
        subscribedHeadlessNotification = notif;
    }

    void UnsubscribeHeadlessNotificationHandlersLocked() {
        MediaPlaybackNotificationManager? notif = subscribedHeadlessNotification;
        if (notif == null) {
            return;
        }
        subscribedHeadlessNotification = null;
        notif.PlayRequested -= headlessPlayHandler;
        notif.PauseRequested -= headlessPauseHandler;
        notif.PlayPauseRequested -= headlessPlayPauseHandler;
        notif.StopRequested -= headlessStopHandler;
        notif.SkipPreviousRequested -= headlessSkipPrevHandler;
        notif.SkipNextRequested -= headlessSkipNextHandler;
        notif.Rewind10Requested -= headlessRewind10Handler;
        notif.Forward10Requested -= headlessForward10Handler;
        notif.SeekRequestedMs -= headlessSeekMsHandler;
    }

    /// <summary>Toggles play/pause from background service or headless bridge.</summary>
    public (bool ok, string message) TogglePlayPauseFromBridge() {
        RealtimePlayerEngine? eng = Engine;
        if (eng == null || AudioOutput == null || eng.TotalSeconds <= 0) {
            return (false, "No active track loaded in playback engine.");
        }
        return eng.IsPlaying ? PauseFromBridge() : PlayFromBridge();
    }

    /// <summary>Starts or resumes playback from background service or headless bridge.</summary>
    public (bool ok, string message) PlayFromBridge() {
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        if (eng == null || output == null || eng.TotalSeconds <= 0) {
            return (false, "No active track loaded in playback engine.");
        }
        if (!eng.IsPlaying) {
            if (!FocusManager.RequestFocus()) {
                return (false, "Audio focus denied by system.");
            }
            if (eng.TotalSeconds > 0 && eng.CurrentSeconds >= eng.TotalSeconds - 0.05) {
                eng.Seek(0);
            }
            eng.IsPlaying = true;
            output.Start();
            NotificationManager?.UpdatePlaybackState(true, eng.CurrentSeconds, showNotification: true);
            NotifyPlaybackStateChanged(true, eng.CurrentSeconds, eng.TotalSeconds);
        }
        return (true, $"Playback play active (isPlaying={eng.IsPlaying}).");
    }

    /// <summary>Pauses playback from background service or headless bridge.</summary>
    public (bool ok, string message) PauseFromBridge() {
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        if (eng == null || output == null) {
            return (false, "Playback engine is not attached.");
        }
        FocusManager.NotifyUserPaused();
        if (eng.IsPlaying) {
            eng.IsPlaying = false;
            output.Pause();
        }
        NotificationManager?.UpdatePlaybackState(false, eng.CurrentSeconds, showNotification: true);
        NotifyPlaybackStateChanged(false, eng.CurrentSeconds, eng.TotalSeconds);
        return (true, $"Playback paused (isPlaying={eng.IsPlaying}).");
    }

    /// <summary>Stops playback and clears the foreground session from background service or headless bridge.</summary>
    public (bool ok, string message) StopFromBridge() {
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        FocusManager.AbandonFocus();
        if (eng != null) {
            eng.SetPerformancePreviewTake(null, enabled: false);
            eng.IsPlaying = false;
            eng.Seek(0);
        }
        output?.Stop();
        NotificationManager?.UpdatePlaybackState(false, 0.0, showNotification: false);
        NotifyPlaybackStateChanged(false, 0.0, eng?.TotalSeconds ?? 0.0, hasSession: false);
        return (true, "Playback stopped.");
    }

    /// <summary>Seeks playback to an absolute timestamp in seconds.</summary>
    public (bool ok, string message) SeekFromBridge(double seconds) {
        RealtimePlayerEngine? eng = Engine;
        if (eng == null || eng.TotalSeconds <= 0) {
            return (false, "No seekable track loaded.");
        }
        double target = Math.Clamp(seconds, 0.0, Math.Max(0.0, eng.TotalSeconds - 0.05));
        eng.Seek(target);
        NotificationManager?.UpdatePlaybackState(eng.IsPlaying, target, showNotification: true);
        NotifyPlaybackStateChanged(eng.IsPlaying, target, eng.TotalSeconds);
        return (true, $"Seeked to {target:0.0}s.");
    }

    /// <summary>Seeks playback relative to the current position in seconds.</summary>
    public (bool ok, string message) SeekRelativeFromBridge(double deltaSeconds) {
        RealtimePlayerEngine? eng = Engine;
        if (eng == null || eng.TotalSeconds <= 0) {
            return (false, "No seekable track loaded.");
        }
        return SeekFromBridge(eng.CurrentSeconds + deltaSeconds);
    }

    /// <summary>Toggles loop mode on the retained playback engine.</summary>
    public (bool ok, string message) ToggleLoopFromBridge() {
        RealtimePlayerEngine? eng = Engine;
        if (eng == null) {
            return (false, "Playback engine is not attached.");
        }
        eng.Loop = !eng.Loop;
        return (true, $"Loop mode now: {eng.Loop}.");
    }

    void HandleFocusPauseRequested(bool isPermanentLoss) {
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        if (eng != null && eng.IsPlaying) {
            eng.IsPlaying = false;
            output?.Pause();
            double pos = eng.CurrentSeconds;
            NotificationManager?.UpdatePlaybackState(false, pos, showNotification: !isPermanentLoss);
            NotifyPlaybackStateChanged(false, pos, eng.TotalSeconds, hasSession: !isPermanentLoss);
            InvokeExternalPlaybackStateChanged(false);
        } else if (isPermanentLoss) {
            NotificationManager?.UpdatePlaybackState(false, eng?.CurrentSeconds ?? 0.0, showNotification: false);
            NotifyPlaybackStateChanged(false, eng?.CurrentSeconds ?? 0.0, eng?.TotalSeconds ?? 0.0, hasSession: false);
            InvokeExternalPlaybackStateChanged(false);
        }
    }

    void HandleFocusResumeRequested() {
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        if (eng == null || output == null || eng.IsPlaying || eng.TotalSeconds <= 0) {
            return;
        }
        eng.IsPlaying = true;
        output.Start();
        double pos = eng.CurrentSeconds;
        NotificationManager?.UpdatePlaybackState(true, pos, showNotification: true);
        NotifyPlaybackStateChanged(true, pos, eng.TotalSeconds);
        InvokeExternalPlaybackStateChanged(true);
    }

    void HandleBecomingNoisy() {
        FocusManager.NotifyUserPaused();
        RealtimePlayerEngine? eng = Engine;
        AndroidAudioOutput? output = AudioOutput;
        if (eng != null && eng.IsPlaying) {
            eng.IsPlaying = false;
            output?.Pause();
            double pos = eng.CurrentSeconds;
            NotificationManager?.UpdatePlaybackState(false, pos, showNotification: true);
            NotifyPlaybackStateChanged(false, pos, eng.TotalSeconds);
            InvokeExternalPlaybackStateChanged(false);
        }
    }

    void InvokeExternalPlaybackStateChanged(bool isPlaying) {
        try {
            ExternalPlaybackStateChanged?.Invoke(isPlaying);
        } catch {
            // Never let UI listeners disrupt focus/noisy callbacks
        }
    }

    void DispatchStateSafely(Func<AppStateSnapshot, AppStateSnapshot> reducer) {
        try {
            Task<StateEpoch> task = StateStore.DispatchAsync(reducer);
            _ = task.ContinueWith(
                static t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        } catch {
            // Best-effort state dispatch during teardown
        }
    }

    static void DisposeSafe(IDisposable? disposable) {
        if (disposable == null) {
            return;
        }
        try {
            disposable.Dispose();
        } catch {
            // Ignore teardown disposal errors
        }
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) {
            return;
        }
        disposed = true;
        ReleaseRetainedComponents();
        TrackLoads.Dispose();
        NoisyReceiver.Dispose();
        FocusManager.Dispose();
        WakeLockController.Dispose();
        try {
            _ = StateStore.DisposeAsync().AsTask();
        } catch {
            // Ignore
        }
        try {
            stateGate.Wait();
            stateGate.Release();
        } catch {
            // Ignore
        }
        stateGate.Dispose();
    }
}
