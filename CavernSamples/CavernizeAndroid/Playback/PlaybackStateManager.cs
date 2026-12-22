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
    bool disposed;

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

    /// <summary>Raised when a detached prior Activity completes a track variant hot-swap on the retained engine.</summary>
    public event Action<RetainedMediaSessionState>? RetainedMediaSwapped;

    /// <summary>Atomically updates retained media state from an external/stale-owner hot-swap and notifies the active UI owner.</summary>
    public void ApplyExternalMediaSwap(RetainedMediaSessionState next) {
        if (disposed || next == null) {
            return;
        }
        stateGate.Wait();
        try {
            retainedMediaState = next;
        } finally {
            stateGate.Release();
        }
        RetainedMediaSwapped?.Invoke(next);
    }

    /// <summary>Persists active media handles/metadata for restoration across Activity recreation.</summary>
    public void SaveRetainedMediaState(RetainedMediaSessionState? state, long ownerToken = 0) {
        if (disposed) {
            return;
        }
        stateGate.Wait();
        try {
            if (ownerToken != 0 && ownerToken != Interlocked.Read(ref currentOwnerToken)) {
                return;
            }
            retainedMediaState = state;
        } finally {
            stateGate.Release();
        }
    }

    /// <summary>Attempts to retrieve retained media handles/metadata saved before Activity teardown.</summary>
    public bool TryGetRetainedMediaState(out RetainedMediaSessionState? state) {
        stateGate.Wait();
        try {
            state = retainedMediaState;
            return state != null;
        } finally {
            stateGate.Release();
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
        long token = Interlocked.Increment(ref currentOwnerToken);
        stateGate.Wait();
        try {
            UnsubscribeHeadlessNotificationHandlersLocked();
            Volatile.Write(ref this.engine, engine);
            Volatile.Write(ref audioOutput, output);
            Volatile.Write(ref usbManager, usb);
            Volatile.Write(ref this.headTracker, headTracker);
            Volatile.Write(ref deviceProfiles, devProfiles);
            Volatile.Write(ref notificationManager, notification);
            Volatile.Write(ref settingsStore, settings);
            Volatile.Write(ref activityDetachedFlag, 0);
        } finally {
            stateGate.Release();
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
        stateGate.Wait();
        try {
            engine = this.engine;
            output = audioOutput;
            usb = usbManager;
            headTracker = this.headTracker;
            devProfiles = deviceProfiles;
            notification = notificationManager;
            return engine != null || output != null;
        } finally {
            stateGate.Release();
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
        if (disposed) {
            return false;
        }
        stateGate.Wait();
        try {
            if (ownerToken != Interlocked.Read(ref currentOwnerToken)) {
                return false;
            }
            Volatile.Write(ref activityDetachedFlag, 1);
            SubscribeHeadlessNotificationHandlersLocked();
        } finally {
            stateGate.Release();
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
        ReleaseRetainedComponents(Interlocked.Read(ref currentOwnerToken));

    /// <summary>Tears down and disposes retained playback components only if <paramref name="ownerToken"/> matches the current owner.</summary>
    public bool ReleaseRetainedComponents(long ownerToken) {
        RealtimePlayerEngine? eng;
        AndroidAudioOutput? output;
        UsbProAudioDeviceManager? usb;
        HeadTrackingManager? ht;
        AudioDeviceProfileManager? devProf;
        MediaPlaybackNotificationManager? notif;
        HeadlessPlaybackBridgeHost? bridge;
        RetainedMediaSessionState? mediaToDispose;

        stateGate.Wait();
        try {
            if (ownerToken != Interlocked.Read(ref currentOwnerToken)) {
                return false;
            }
            UnsubscribeHeadlessNotificationHandlersLocked();
            eng = engine;
            output = audioOutput;
            usb = usbManager;
            ht = headTracker;
            devProf = deviceProfiles;
            notif = notificationManager;
            bridge = headlessBridgeHost;
            mediaToDispose = retainedMediaState;

            engine = null;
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
            stateGate.Release();
        }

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
        DisposeSafe(eng);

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

        NotifyPlaybackStateChanged(false, 0.0, 0.0, hasSession: false);
        return true;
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
        if (disposed) {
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
        stateGate.Dispose();
    }
}
