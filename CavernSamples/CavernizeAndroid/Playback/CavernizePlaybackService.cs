#nullable enable

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>
/// Foreground playback service hosting the active media notification lifecycle and exposing
/// <see cref="CavernizePlaybackBinder"/> for Activity <-> Service component retention.
/// </summary>
[Service(
    Name = "hu.sbence.cavern.cavernize.CavernizePlaybackService",
    Exported = false,
    ForegroundServiceType = Android.Content.PM.ForegroundService.TypeMediaPlayback | Android.Content.PM.ForegroundService.TypeMicrophone)]
public sealed class CavernizePlaybackService : Service {
    internal const string ActionStart = "hu.sbence.cavern.cavernize.PLAYBACK_FGS_START";
    internal const string ActionDetach = "hu.sbence.cavern.cavernize.PLAYBACK_FGS_DETACH";
    internal const string ActionStop = "hu.sbence.cavern.cavernize.PLAYBACK_FGS_STOP";

    /// <summary>Local binder exposing the service instance and shared <see cref="PlaybackStateManager"/>.</summary>
    public sealed class CavernizePlaybackBinder(CavernizePlaybackService service) : Binder {
        public CavernizePlaybackService Service { get; } = service ?? throw new ArgumentNullException(nameof(service));
        public PlaybackStateManager StateManager => PlaybackStateManager.GetOrCreate(Service);
    }

    /// <summary>Binds to <see cref="CavernizePlaybackService"/> from <paramref name="context"/> with auto-create.</summary>
    public static void BindFromContext(Context context, IServiceConnection connection) {
        if (context == null || connection == null) {
            return;
        }
        Context appCtx = context.ApplicationContext ?? context;
        Intent intent = new(appCtx, typeof(CavernizePlaybackService));
        appCtx.BindService(intent, connection, Bind.AutoCreate);
    }

    /// <summary>Unbinds a previously bound <see cref="IServiceConnection"/> safely.</summary>
    public static void UnbindSafe(Context context, IServiceConnection connection) {
        if (context == null || connection == null) {
            return;
        }
        Context appCtx = context.ApplicationContext ?? context;
        try {
            appCtx.UnbindService(connection);
        } catch {
            // Ignore if already unbound or disconnected
        }
    }

    public override IBinder? OnBind(Intent? intent) => new CavernizePlaybackBinder(this);

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) {
        if (intent == null) {
            bool keepAlive;
            lock (MediaPlaybackNotificationManager.ServiceStateLock) {
                keepAlive = MediaPlaybackNotificationManager.isPlaybackActive ||
                            PlaybackStateManager.IsMicrophoneCaptureActive;
            }
            if (!keepAlive) {
                StopSelfCompat(startId);
                return StartCommandResult.NotSticky;
            }
        }
        string? action = intent?.Action;
        bool isStopAction = string.Equals(action, ActionStop, StringComparison.Ordinal);
        bool isDetachAction = string.Equals(action, ActionDetach, StringComparison.Ordinal);

        Notification? activeNotif;
        bool shouldStop;
        bool shouldDetach;
        lock (MediaPlaybackNotificationManager.ServiceStateLock) {
            MediaPlaybackNotificationManager.activeInstance = this;
            MediaPlaybackNotificationManager.lastStartId = startId;
            MediaPlaybackNotificationManager.serviceStartRequested = false;
            if (isStopAction) {
                MediaPlaybackNotificationManager.isPlaybackActive = false;
                MediaPlaybackNotificationManager.pendingStop = true;
            }
            activeNotif = MediaPlaybackNotificationManager.activeServiceNotification;
            shouldStop = isStopAction || intent == null || MediaPlaybackNotificationManager.pendingStop;
            shouldDetach = !shouldStop && !MediaPlaybackNotificationManager.isPlaybackActive && !PlaybackStateManager.IsMicrophoneCaptureActive;
        }

        if (isDetachAction && shouldDetach) {
            StopForegroundCompat(removeNotification: false);
            return StartCommandResult.NotSticky;
        }

        Notification notif = activeNotif ?? MediaPlaybackNotificationManager.BuildFallbackNotification(this);
        bool fgOk = TryStartForegroundCompat(MediaPlaybackNotificationManager.NotificationId, notif);

        if (shouldStop || !fgOk) {
            lock (MediaPlaybackNotificationManager.ServiceStateLock) {
                if (!MediaPlaybackNotificationManager.isPlaybackActive) {
                    MediaPlaybackNotificationManager.pendingStop = false;
                }
            }
            if (fgOk) {
                StopForegroundCompat(removeNotification: true);
            }
            StopSelfCompat(startId);
            return StartCommandResult.NotSticky;
        }

        if (shouldDetach) {
            StopForegroundCompat(removeNotification: false);
            return StartCommandResult.NotSticky;
        }

        return StartCommandResult.Sticky;
    }

    internal void DetachFromForeground(Notification updatedNotif) {
        lock (MediaPlaybackNotificationManager.ServiceStateLock) {
            if (MediaPlaybackNotificationManager.isPlaybackActive ||
                MediaPlaybackNotificationManager.pendingStop ||
                PlaybackStateManager.IsMicrophoneCaptureActive ||
                !ReferenceEquals(MediaPlaybackNotificationManager.activeInstance, this)) {
                return;
            }
        }
        StopForegroundCompat(removeNotification: false);
    }

    internal void StopFromManager(int expectedStartId) {
        int startIdToStop;
        lock (MediaPlaybackNotificationManager.ServiceStateLock) {
            if (!MediaPlaybackNotificationManager.pendingStop ||
                MediaPlaybackNotificationManager.isPlaybackActive ||
                PlaybackStateManager.IsMicrophoneCaptureActive ||
                !ReferenceEquals(MediaPlaybackNotificationManager.activeInstance, this)) {
                return;
            }
            MediaPlaybackNotificationManager.pendingStop = false;
            startIdToStop = MediaPlaybackNotificationManager.lastStartId != 0
                ? MediaPlaybackNotificationManager.lastStartId
                : expectedStartId;
        }
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startIdToStop);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android34.0")]
    public override void OnTimeout(int startId) {
        if (OperatingSystem.IsAndroidVersionAtLeast(34)) {
            base.OnTimeout(startId);
        }
        HandleServiceTimeout(startId, Android.Content.PM.ForegroundService.TypeShortService);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android35.0")]
    public override void OnTimeout(int startId, Android.Content.PM.ForegroundService fgsType) {
        if (OperatingSystem.IsAndroidVersionAtLeast(35)) {
            base.OnTimeout(startId, fgsType);
        }
        HandleServiceTimeout(startId, fgsType);
    }

    void HandleServiceTimeout(int startId, Android.Content.PM.ForegroundService fgsType) {
        AppLogger.Warn($"CavernizePlaybackService.OnTimeout(startId={startId}, fgsType={fgsType})");
        lock (MediaPlaybackNotificationManager.ServiceStateLock) {
            MediaPlaybackNotificationManager.isPlaybackActive = false;
            MediaPlaybackNotificationManager.pendingStop = false;
        }
        PlaybackStateManager stateMgr = PlaybackStateManager.GetOrCreate(this);
        stateMgr.StopLiveMicAndCalibrations();
        stateMgr.StopFromBridge();
        stateMgr.NotifyLiveMicActive(false);
        if (stateMgr.IsActivityDetached) {
            stateMgr.ReleaseRetainedComponents();
        }
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startId);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    Android.Content.PM.ForegroundService ResolveForegroundServiceType() {
        Android.Content.PM.ForegroundService fgsType = Android.Content.PM.ForegroundService.TypeMediaPlayback;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) &&
            PlaybackStateManager.IsMicrophoneCaptureActive &&
            CheckSelfPermission("android.permission.RECORD_AUDIO") == Permission.Granted &&
            (!OperatingSystem.IsAndroidVersionAtLeast(34) ||
             CheckSelfPermission("android.permission.FOREGROUND_SERVICE_MICROPHONE") == Permission.Granted)) {
            fgsType |= Android.Content.PM.ForegroundService.TypeMicrophone;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(35) &&
            CheckSelfPermission("android.permission.FOREGROUND_SERVICE_MEDIA_PROCESSING") == Permission.Granted) {
            try {
#pragma warning disable CS0618, CA1422
                var info = PackageManager?.GetServiceInfo(
                    new ComponentName(this, Java.Lang.Class.FromType(typeof(CavernizePlaybackService))),
                    PackageInfoFlags.MatchDefaultOnly);
#pragma warning restore CS0618, CA1422
                if (info != null && (info.ForegroundServiceType & Android.Content.PM.ForegroundService.TypeMediaProcessing) != 0) {
                    fgsType |= Android.Content.PM.ForegroundService.TypeMediaProcessing;
                }
            } catch {
                // Keep declared foreground service types
            }
        }
        return fgsType;
    }

    bool TryStartForegroundCompat(int id, Notification notification) {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) {
            try {
                StartForeground(id, notification);
                return true;
            } catch (Exception ex) {
                AppLogger.Warn($"CavernizePlaybackService.StartForeground failed: {ex.Message}");
                return false;
            }
        }

        Android.Content.PM.ForegroundService fgsType = ResolveForegroundServiceType();
        try {
            StartForeground(id, notification, fgsType);
            return true;
        } catch (Exception ex) {
            if ((fgsType & Android.Content.PM.ForegroundService.TypeMicrophone) != 0) {
                AppLogger.Warn($"CavernizePlaybackService.StartForeground with TypeMicrophone failed ({ex.Message}); retrying TypeMediaPlayback.");
                try {
                    StartForeground(id, notification, Android.Content.PM.ForegroundService.TypeMediaPlayback);
                    return true;
                } catch (Exception retryEx) {
                    if (OperatingSystem.IsAndroidVersionAtLeast(31) && retryEx is ForegroundServiceStartNotAllowedException) {
                        AppLogger.Warn($"CavernizePlaybackService.StartForeground blocked: {retryEx.Message}");
                        return false;
                    }
                    AppLogger.Warn($"CavernizePlaybackService.StartForeground retry failed: {retryEx.Message}");
                    return false;
                }
            }
            if (OperatingSystem.IsAndroidVersionAtLeast(31) && ex is ForegroundServiceStartNotAllowedException) {
                AppLogger.Warn($"CavernizePlaybackService.StartForeground blocked: {ex.Message}");
                return false;
            }
            AppLogger.Warn($"CavernizePlaybackService.StartForeground failed: {ex.Message}");
            return false;
        }
    }

    void StopForegroundCompat(bool removeNotification) {
        try {
            if (OperatingSystem.IsAndroidVersionAtLeast(24)) {
                StopForeground(removeNotification ? StopForegroundFlags.Remove : StopForegroundFlags.Detach);
            } else {
#pragma warning disable CS0618, CA1422
                StopForeground(removeNotification);
#pragma warning restore CS0618, CA1422
            }
        } catch {
            // Ignore
        }
    }

    void StopSelfCompat(int startId) {
        try {
            if (startId > 0) {
                StopSelfResult(startId);
            } else {
                StopSelf();
            }
        } catch {
            try {
                StopSelf();
            } catch {
                // Ignore
            }
        }
    }

    public override void OnTaskRemoved(Intent? rootIntent) {
        int startId;
        lock (MediaPlaybackNotificationManager.ServiceStateLock) {
            MediaPlaybackNotificationManager.isPlaybackActive = false;
            MediaPlaybackNotificationManager.pendingStop = true;
            startId = MediaPlaybackNotificationManager.lastStartId;
        }
        MediaPlaybackNotificationManager.onTaskRemovedCallback?.Invoke();
        PlaybackStateManager stateMgr = PlaybackStateManager.GetOrCreate(this);
        stateMgr.StopLiveMicAndCalibrations();
        stateMgr.StopFromBridge();
        stateMgr.NotifyLiveMicActive(false);
        if (stateMgr.IsActivityDetached) {
            stateMgr.ReleaseRetainedComponents();
        }
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startId);
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy() {
        lock (MediaPlaybackNotificationManager.ServiceStateLock) {
            if (ReferenceEquals(MediaPlaybackNotificationManager.activeInstance, this)) {
                MediaPlaybackNotificationManager.activeInstance = null;
                MediaPlaybackNotificationManager.lastStartId = 0;
            }
            MediaPlaybackNotificationManager.serviceStartRequested = false;
            MediaPlaybackNotificationManager.pendingStop = false;
        }
        base.OnDestroy();
    }
}
