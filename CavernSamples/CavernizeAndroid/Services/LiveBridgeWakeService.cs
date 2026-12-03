using System.Net.Http.Headers;
using System.Text.Json;

using Android.App;
using Android.Content;
using Android.OS;

using CavernizeAndroid.Language;

namespace CavernizeAndroid.Services;

/// <summary>
/// Lightweight opt-in Foreground Service (<c>dataSync</c>) that stays on standby in the background
/// even when Cavernize Android is closed — listening for cryptographically signed AI wake requests
/// on the paired Cloudflare Worker channel and presenting a native BiometricPrompt approval overlay.
/// </summary>
[Service(Exported = false, ForegroundServiceType = Android.Content.PM.ForegroundService.TypeRemoteMessaging | Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class LiveBridgeWakeService : Service {
    const int StandbyNotificationId = 9055;
    const int WakeAlertNotificationId = 9056;
    const string StandbyChannelId = "cavernize_live_bridge_standby";
    const string WakeAlertChannelId = "cavernize_live_bridge_wake_alert";
    const string ActionStopStandby = "hu.sbence.cavern.cavernize.ACTION_STOP_LIVE_BRIDGE_STANDBY";

    static readonly HttpClient http = BuildClient();
    static readonly object ServiceStateLock = new();
    static LiveBridgeWakeService activeInstance;
    static bool isRunning;
    static bool serviceStartRequested;
    static bool pendingStop;
    static int lastStartId;
    static CancellationTokenSource activeLoopCts;

    public static bool IsRunning {
        get {
            lock (ServiceStateLock) {
                return isRunning;
            }
        }
    }

    static HttpClient BuildClient() {
        HttpClient client = new() { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CavernizeAndroid-WakeService", "2.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public static void SyncStandbyState(Context context, AppSettingsStore store) {
        if (context == null || store == null) {
            return;
        }
        Context appCtx = context.ApplicationContext ?? context;
        bool shouldRun = store.LiveBridgeStandbyEnabled &&
                         LiveDiagnosticBridgeService.HasPairedSecret(store) &&
                         LiveDiagnosticBridgeService.TryNormalizeRelayUrl(store.LiveRelayUrl, out _);
        if (shouldRun) {
            Start(appCtx);
        } else {
            Stop(appCtx);
        }
    }

    static void Start(Context context) {
        if (context == null) {
            return;
        }
        Context appCtx = context.ApplicationContext ?? context;
        lock (ServiceStateLock) {
            pendingStop = false;
            serviceStartRequested = true;
        }
        Intent intent = new(appCtx, typeof(LiveBridgeWakeService));
        try {
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) {
                appCtx.StartForegroundService(intent);
            } else {
                appCtx.StartService(intent);
            }
        } catch (Exception ex) {
            lock (ServiceStateLock) {
                if (activeInstance == null) {
                    serviceStartRequested = false;
                }
            }
            AppLogger.Warn("CLOUD", $"LiveBridgeWakeService.Start failed: {ex.Message}");
        }
    }

    public static void Stop(Context context) {
        if (context == null) {
            return;
        }
        LiveBridgeWakeService svcToStop;
        int stopStartId;
        CancellationTokenSource ctsToCancel;
        lock (ServiceStateLock) {
            isRunning = false;
            pendingStop = serviceStartRequested || activeInstance != null;
            ctsToCancel = activeLoopCts;
            svcToStop = activeInstance;
            stopStartId = lastStartId;
        }
        try {
            ctsToCancel?.Cancel();
        } catch {
            // Ignore
        }
        LiveDiagnosticBridgeService.NotifyStateChanged();
        if (svcToStop != null) {
            new Handler(Looper.MainLooper).Post(() => svcToStop.StopOnMainThread(stopStartId));
        }
    }

    void StopOnMainThread(int expectedStartId) {
        int startIdToStop;
        lock (ServiceStateLock) {
            if (!pendingStop || isRunning || !ReferenceEquals(activeInstance, this)) {
                return;
            }
            pendingStop = false;
            startIdToStop = lastStartId != 0 ? lastStartId : expectedStartId;
        }
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startIdToStop);
    }

    public override IBinder OnBind(Intent intent) => null;

    public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId) {
        bool isActionStop = string.Equals(intent?.Action, ActionStopStandby, StringComparison.Ordinal);
        bool shouldStop;
        lock (ServiceStateLock) {
            activeInstance = this;
            lastStartId = startId;
            serviceStartRequested = false;
            if (isActionStop) {
                pendingStop = true;
                isRunning = false;
            }
            shouldStop = isActionStop || intent == null || pendingStop;
        }

        if (isActionStop) {
            AppSettingsStore store = new(this);
            store.LiveBridgeStandbyEnabled = false;
        }

        EnsureNotificationChannels();
        Notification standbyNotif = BuildStandbyNotification();
        bool fgOk = TryStartForegroundCompat(StandbyNotificationId, standbyNotif);

        if (!fgOk || shouldStop) {
            CancellationTokenSource ctsToCancel;
            lock (ServiceStateLock) {
                isRunning = false;
                pendingStop = false;
                ctsToCancel = activeLoopCts;
            }
            try {
                ctsToCancel?.Cancel();
            } catch {
                // Ignore
            }
            LiveDiagnosticBridgeService.NotifyStateChanged();
            if (fgOk) {
                StopForegroundCompat(removeNotification: true);
            }
            StopSelfCompat(startId);
            return StartCommandResult.NotSticky;
        }

        CancellationTokenSource myCts = null;
        bool shouldSpawnLoop = false;
        lock (ServiceStateLock) {
            if (activeLoopCts == null || activeLoopCts.IsCancellationRequested) {
                activeLoopCts?.Dispose();
                activeLoopCts = new CancellationTokenSource();
                myCts = activeLoopCts;
                isRunning = true;
                shouldSpawnLoop = true;
            }
        }
        if (shouldSpawnLoop) {
            LiveDiagnosticBridgeService.NotifyStateChanged();
            CancellationToken ct = myCts.Token;
            _ = Task.Run(() => WakePollLoopAsync(myCts, ct, startId));
        }
        return StartCommandResult.Sticky;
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
        AppLogger.Warn("CLOUD", $"LiveBridgeWakeService.OnTimeout(startId={startId}, fgsType={fgsType}) — stopping standby cleanly.");
        CancellationTokenSource ctsToCancel;
        lock (ServiceStateLock) {
            isRunning = false;
            pendingStop = serviceStartRequested || activeInstance != null;
            ctsToCancel = activeLoopCts;
        }
        try {
            ctsToCancel?.Cancel();
        } catch {
            // Ignore
        }
        LiveDiagnosticBridgeService.NotifyStateChanged();
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startId);
    }

    public override void OnDestroy() {
        CancellationTokenSource ctsToCancel;
        lock (ServiceStateLock) {
            if (ReferenceEquals(activeInstance, this)) {
                activeInstance = null;
                lastStartId = 0;
            }
            isRunning = false;
            serviceStartRequested = false;
            pendingStop = false;
            ctsToCancel = activeLoopCts;
        }
        try {
            ctsToCancel?.Cancel();
        } catch {
            // Ignore
        }
        LiveDiagnosticBridgeService.NotifyStateChanged();
        base.OnDestroy();
    }

    async Task WakePollLoopAsync(CancellationTokenSource myCts, CancellationToken ct, int myStartId) {
        int consecutiveIdle = 0;
        try {
            while (!ct.IsCancellationRequested) {
                AppSettingsStore store = new(this);
                if (!store.LiveBridgeStandbyEnabled) {
                    break;
                }
                string pairHex = LiveDiagnosticBridgeService.LoadPairSecretHex(store);
                if (string.IsNullOrEmpty(pairHex) || !LiveDiagnosticBridgeService.TryNormalizeRelayUrl(store.LiveRelayUrl, out string baseUrl)) {
                    await Task.Delay(15_000, ct).ConfigureAwait(false);
                    continue;
                }

                try {
                    string devHash = LiveDiagnosticBridgeService.ComputeWakeChannelHash(pairHex);
                    using HttpRequestMessage req = new(HttpMethod.Get, $"{baseUrl}/v1/wake/poll");
                    req.Headers.Add("X-Device-Hash", devHash);
                    using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode) {
                        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        using JsonDocument doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("hasWake", out JsonElement hasEl) &&
                            hasEl.GetBoolean() &&
                            doc.RootElement.TryGetProperty("wake", out JsonElement wakeEl)) {
                            consecutiveIdle = 0;
                            LiveBridgeWakeRequest wakeReq = new() {
                                WakeId = wakeEl.TryGetProperty("wakeId", out JsonElement idEl) ? (idEl.GetString() ?? "") : "",
                                TimestampUnix = wakeEl.TryGetProperty("timestampUnix", out JsonElement tsEl) && tsEl.TryGetInt64(out long ts) ? ts : 0,
                                RequestedTier = wakeEl.TryGetProperty("requestedTier", out JsonElement tEl) && tEl.TryGetInt32(out int t) ? Math.Clamp(t, 0, 2) : 1,
                                DurationSeconds = wakeEl.TryGetProperty("durationSeconds", out JsonElement dEl) && dEl.TryGetInt32(out int d) ? Math.Clamp(d, 300, 3600) : 1800,
                                Reason = wakeEl.TryGetProperty("reason", out JsonElement rEl) ? (rEl.GetString() ?? "") : "",
                                Requester = wakeEl.TryGetProperty("requester", out JsonElement rqEl) ? (rqEl.GetString() ?? "AI") : "AI",
                                Signature = wakeEl.TryGetProperty("signature", out JsonElement sEl) ? (sEl.GetString() ?? "") : ""
                            };

                            if (LiveDiagnosticBridgeService.VerifyWakeRequestSignature(pairHex, wakeReq, out string rejectReason)) {
                                LiveDiagnosticBridgeService.StorePendingWakeRequest(wakeReq);
                                TriggerBiometricPromptOverlay(wakeReq);
                            } else {
                                AppLogger.Warn("CLOUD", $"LiveBridgeWakeService rejected wake '{wakeReq.WakeId}': {rejectReason}");
                                _ = LiveDiagnosticBridgeService.DenyWakeRequestAsync(store, wakeReq.WakeId, rejectReason);
                            }
                        } else {
                            consecutiveIdle = Math.Min(consecutiveIdle + 1, 10);
                        }
                    }

                    // Also poll Zero-Secret Ephemeral P-256 Smart Knock inbox (authenticated by X-Device-Hash)
                    if (store.LiveBridgeSmartKnockEnabled) {
                        using HttpRequestMessage kReq = new(HttpMethod.Get, $"{baseUrl}/v1/knock/poll");
                        kReq.Headers.Add("X-Device-Hash", devHash);
                        using HttpResponseMessage kResp = await http.SendAsync(kReq, ct).ConfigureAwait(false);
                        if (kResp.IsSuccessStatusCode) {
                            string kBody = await kResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                            using JsonDocument kDoc = JsonDocument.Parse(kBody);
                            if (kDoc.RootElement.TryGetProperty("hasKnock", out JsonElement hkEl) &&
                                hkEl.GetBoolean() &&
                                kDoc.RootElement.TryGetProperty("knock", out JsonElement knockEl)) {
                                consecutiveIdle = 0;
                                string knockReqId = knockEl.TryGetProperty("knockReqId", out JsonElement idEl) ? (idEl.GetString() ?? "") : "";
                                string clientPub = knockEl.TryGetProperty("clientPubKey", out JsonElement pkEl) ? (pkEl.GetString() ?? "") : "";
                                string knockId = LiveDiagnosticBridgeService.ComputeKnockChannelId(pairHex);
                                string sas = LiveDiagnosticBridgeService.ComputeKnockSasCode(knockId, knockReqId, clientPub);
                                LiveBridgeKnockRequest knockReq = new() {
                                    KnockReqId = knockReqId,
                                    ClientPubKeyB64 = clientPub,
                                    SasCode = sas,
                                    RequestedScope = knockEl.TryGetProperty("requestedScope", out JsonElement scEl) ? (scEl.GetString() ?? "session") : "session",
                                    RequestedTier = knockEl.TryGetProperty("requestedTier", out JsonElement tEl) && tEl.TryGetInt32(out int kt) ? Math.Clamp(kt, 0, 2) : 2,
                                    DurationSeconds = knockEl.TryGetProperty("durationSeconds", out JsonElement dEl) && dEl.TryGetInt32(out int kd) ? Math.Clamp(kd, 300, 3600) : 3600,
                                    Reason = knockEl.TryGetProperty("reason", out JsonElement rEl) ? (rEl.GetString() ?? "") : "",
                                    Requester = knockEl.TryGetProperty("requester", out JsonElement rqEl) ? (rqEl.GetString() ?? "AI Studio") : "AI Studio"
                                };
                                if (!string.IsNullOrEmpty(knockReq.KnockReqId) && !string.IsNullOrEmpty(knockReq.ClientPubKeyB64)) {
                                    LiveDiagnosticBridgeService.StorePendingKnockRequest(knockReq);
                                    TriggerSmartKnockOverlay(knockReq);
                                }
                            }
                        }
                    }
                } catch (System.OperationCanceledException) {
                    break;
                } catch {
                    consecutiveIdle = Math.Min(consecutiveIdle + 1, 10);
                }

                // Adaptive backoff: 4s when recently active, 10s in quiet standby (minimal battery & KV quota)
                int delayMs = consecutiveIdle >= 4 ? 10_000 : 4_000;
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        } catch (System.OperationCanceledException) {
            // Normal shutdown
        } finally {
            bool isCurrentLoop;
            LiveBridgeWakeService svc = null;
            lock (ServiceStateLock) {
                isCurrentLoop = ReferenceEquals(myCts, activeLoopCts);
                if (isCurrentLoop) {
                    isRunning = false;
                    activeLoopCts = null;
                    svc = activeInstance;
                }
            }
            try {
                myCts.Dispose();
            } catch {
                // Ignore
            }
            if (isCurrentLoop) {
                LiveDiagnosticBridgeService.NotifyStateChanged();
                if (svc != null) {
                    new Handler(Looper.MainLooper).Post(() => {
                        lock (ServiceStateLock) {
                            if (isRunning || serviceStartRequested || !ReferenceEquals(activeInstance, svc) || lastStartId != myStartId) {
                                return;
                            }
                        }
                        svc.StopForegroundCompat(removeNotification: true);
                        svc.StopSelfCompat(myStartId);
                    });
                }
            }
        }
    }

    void TriggerBiometricPromptOverlay(LiveBridgeWakeRequest wakeReq) {
        Intent authIntent = new(this, typeof(LiveBridgeAuthActivity));
        authIntent.PutExtra(LiveBridgeAuthActivity.ExtraWakeId, wakeReq.WakeId);
        authIntent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);

        PendingIntentFlags piFlags = OperatingSystem.IsAndroidVersionAtLeast(23)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            : PendingIntentFlags.UpdateCurrent;
        PendingIntent fullScreenPi = PendingIntent.GetActivity(this, WakeAlertNotificationId, authIntent, piFlags);

        AndroidStrings S = AndroidStrings.Active;
        string title = S["LiveBridgeWakeNotifTitle"];
        string text = string.Format(S["LiveBridgeWakeNotifBodyFmt"], wakeReq.RequestedTier, wakeReq.DurationSeconds / 60, wakeReq.Reason);

        NotificationManager nm = (NotificationManager)GetSystemService(NotificationService);
        if (nm != null) {
            Notification.Builder b = new(this, WakeAlertChannelId);
            b.SetSmallIcon(Resource.Drawable.cavern_logo)
                .SetContentTitle(title)
                .SetContentText(text)
                .SetCategory(Notification.CategoryCall)
                .SetAutoCancel(true)
                .SetContentIntent(fullScreenPi)
                .SetFullScreenIntent(fullScreenPi, true);
            nm.Notify(WakeAlertNotificationId, b.Build());
        }

        try {
            StartActivity(authIntent);
        } catch (Exception ex) {
            AppLogger.Info("CLOUD", $"Direct wake overlay deferred to high-priority notification ({ex.GetType().Name}).");
        }
    }

    void TriggerSmartKnockOverlay(LiveBridgeKnockRequest knockReq) {
        Intent authIntent = new(this, typeof(LiveBridgeAuthActivity));
        authIntent.PutExtra(LiveBridgeAuthActivity.ExtraKnockReqId, knockReq.KnockReqId);
        authIntent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);

        PendingIntentFlags piFlags = OperatingSystem.IsAndroidVersionAtLeast(23)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            : PendingIntentFlags.UpdateCurrent;
        PendingIntent fullScreenPi = PendingIntent.GetActivity(this, WakeAlertNotificationId + 2, authIntent, piFlags);

        AndroidStrings S = AndroidStrings.Active;
        string title = S["LiveBridgeKnockNotifTitle"];
        string text = string.Format(S["LiveBridgeKnockNotifBodyFmt"], knockReq.SasCode, knockReq.Requester, knockReq.Reason);

        NotificationManager nm = (NotificationManager)GetSystemService(NotificationService);
        if (nm != null) {
            Notification.Builder b = new(this, WakeAlertChannelId);
            b.SetSmallIcon(Resource.Drawable.cavern_logo)
                .SetContentTitle(title)
                .SetContentText(text)
                .SetCategory(Notification.CategoryCall)
                .SetAutoCancel(true)
                .SetContentIntent(fullScreenPi)
                .SetFullScreenIntent(fullScreenPi, true);
            nm.Notify(WakeAlertNotificationId, b.Build());
        }

        try {
            StartActivity(authIntent);
        } catch (Exception ex) {
            AppLogger.Info("CLOUD", $"Direct Smart Knock overlay deferred to notification ({ex.GetType().Name}).");
        }
    }

    void EnsureNotificationChannels() {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) {
            return;
        }
        NotificationManager nm = (NotificationManager)GetSystemService(NotificationService);
        if (nm == null) {
            return;
        }
        NotificationChannel standby = new(StandbyChannelId, "Live Bridge Standby", NotificationImportance.Min) {
            Description = "Lightweight background listener for paired AI fingerprint connection requests"
        };
        standby.SetShowBadge(false);
        nm.CreateNotificationChannel(standby);

        NotificationChannel alert = new(WakeAlertChannelId, "AI Connection Requests", NotificationImportance.High) {
            Description = "Biometric approval prompts when your paired AI requests a live connection",
            LockscreenVisibility = NotificationVisibility.Public
        };
        alert.EnableVibration(true);
        nm.CreateNotificationChannel(alert);
    }

    Notification BuildStandbyNotification() {
        AndroidStrings S = AndroidStrings.Active;
        Intent openIntent = new(this, typeof(MainActivity));
        openIntent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        PendingIntentFlags piFlags = OperatingSystem.IsAndroidVersionAtLeast(23)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            : PendingIntentFlags.UpdateCurrent;
        PendingIntent openPi = PendingIntent.GetActivity(this, StandbyNotificationId, openIntent, piFlags);

        Intent stopIntent = new(this, typeof(LiveBridgeWakeService));
        stopIntent.SetAction(ActionStopStandby);
        PendingIntent stopPi = PendingIntent.GetService(this, StandbyNotificationId + 1, stopIntent, piFlags);

        Notification.Builder b = new(this, StandbyChannelId);
        b.SetSmallIcon(Resource.Drawable.cavern_logo)
            .SetContentTitle(S["LiveBridgeStandbyNotifTitle"])
            .SetContentText(S["LiveBridgeStandbyNotifBody"])
            .SetOngoing(true)
            .SetContentIntent(openPi);
        if (OperatingSystem.IsAndroidVersionAtLeast(23)) {
            Notification.Action stopAct = new Notification.Action.Builder(
                Android.Graphics.Drawables.Icon.CreateWithResource(this, Resource.Drawable.cavern_logo),
                S["LiveBridgeStopStandbyBtn"],
                stopPi).Build();
            b.AddAction(stopAct);
        }
        return b.Build();
    }

    bool TryStartForegroundCompat(int id, Notification notification) {
        try {
            if (OperatingSystem.IsAndroidVersionAtLeast(34)) {
                StartForeground(id, notification, Android.Content.PM.ForegroundService.TypeRemoteMessaging);
            } else if (OperatingSystem.IsAndroidVersionAtLeast(29)) {
                StartForeground(id, notification, Android.Content.PM.ForegroundService.TypeDataSync);
            } else {
                StartForeground(id, notification);
            }
            return true;
        } catch (Exception ex) {
            if (OperatingSystem.IsAndroidVersionAtLeast(31) && ex is ForegroundServiceStartNotAllowedException) {
                AppLogger.Warn("CLOUD", $"LiveBridgeWakeService.StartForeground blocked: {ex.Message}");
                return false;
            }
            AppLogger.Warn("CLOUD", $"LiveBridgeWakeService.StartForeground failed: {ex.Message}");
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
}
