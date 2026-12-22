using System.Runtime.Versioning;

using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.WorkerContracts;
using CavernizeAndroid.Audio;

using IOPath = System.IO.Path;

namespace CavernizeAndroid.Services;

/// <summary>
/// Android 14/15 <c>mediaProcessing</c> Foreground Service owning offline spatial export execution so long renders
/// survive <see cref="MainActivity.OnDestroy"/>, screen-off, and task swipe, with <c>StatFs</c> free-space preflight,
/// atomic <see cref="MediaStore"/> <c>IS_PENDING</c> commit/cleanup, and 5.5-hour timeout checkpointing.
/// </summary>
[Service(
    Name = "hu.sbence.cavern.cavernize.ExportMediaProcessingService",
    Exported = false,
    ForegroundServiceType = Android.Content.PM.ForegroundService.TypeMediaProcessing)]
public sealed class ExportMediaProcessingService : Service {
    const int ExportNotificationId = 9062;
    const string ChannelId = "cavernize_media_export";
    const string ActionStartOrUpdate = "hu.sbence.cavern.cavernize.ACTION_EXPORT_MEDIA_PROCESSING";
    const string ActionCancel = "hu.sbence.cavern.cavernize.ACTION_CANCEL_EXPORT_MEDIA_PROCESSING";
    const long PreflightOverheadBytes = 512L * 1024L * 1024L;
    static readonly TimeSpan CheckpointTimeout = TimeSpan.FromHours(5.5);

    static readonly SemaphoreSlim ExportQueueGate = new(1, 1);
    static readonly object StateLock = new();
    static CancellationTokenSource activeExportCts;
    static ExportMediaProcessingService activeServiceInstance;
    static bool isExportActive;
    static bool serviceStartRequested;
    static bool pendingStop;
    static int lastStartId;
    static string activeTitle = "Exporting Spatial Audio";
    static double activeProgress;
    static long lastNotifTicks;

    /// <summary>True while an offline spatial export job or batch is actively running.</summary>
    public static bool IsExportActive {
        get {
            lock (StateLock) {
                return isExportActive;
            }
        }
    }

    /// <summary>Raised on export progress changes (<c>(progress 0..1, statusLabel)</c>).</summary>
    public static event Action<double, string> ExportProgress;

    /// <summary>
    /// Returns the shared out-of-process <see cref="IWorkerExecutionHost"/> coordinating <c>:worker</c> jobs.
    /// </summary>
    public static IWorkerExecutionHost GetWorkerExecutionHost(Context context) =>
        CavernizeAndroid.Worker.WorkerJobCoordinator.GetShared(context);

    /// <summary>
    /// Returns true when the out-of-process <c>:worker</c> execution host is currently connected.
    /// </summary>
    public static bool IsWorkerHostConnected(Context context) {
        try {
            Context appCtx = context?.ApplicationContext ?? context ?? Application.Context;
            return appCtx != null && GetWorkerExecutionHost(appCtx)?.IsWorkerConnected == true;
        } catch {
            return false;
        }
    }

    /// <summary>
    /// Enqueues a single <see cref="StudioBatchExportJob"/> on the service-owned background worker
    /// so it survives Activity lifecycle teardown and screen-off.
    /// </summary>
    public static Task<StudioBatchExportResult> EnqueueSingleExportAsync(
        Context context,
        CavernizeTrack track,
        StudioBatchExportJob job,
        Action<double> onProgress = null,
        string title = null,
        CancellationToken callerToken = default) {
        if (job == null) {
            throw new ArgumentNullException(nameof(job));
        }
        Context appCtx = context?.ApplicationContext ?? context ?? Application.Context;
        string displayTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (!string.IsNullOrWhiteSpace(job.TrackName) ? $"Exporting {job.TrackName}" : "Exporting Spatial Audio");

        return Task.Run(async () => {
            await ExportQueueGate.WaitAsync().ConfigureAwait(false);
            CancellationTokenSource linkedCts = null;
            try {
                CancellationToken serviceToken = BeginExportSession(appCtx, displayTitle);
                linkedCts = callerToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(serviceToken, callerToken)
                    : null;
                CancellationToken effectiveToken = linkedCts?.Token ?? serviceToken;

                PrepareJobEnvironment(appCtx, job);
                UpdateProgress(appCtx, 0.0, displayTitle, forceNotif: true, onProgress);

                StudioBatchExportResult result = StudioBatchExporter.ExportSingle(
                    track,
                    job,
                    p => UpdateProgress(appCtx, p, displayTitle, forceNotif: false, onProgress),
                    effectiveToken);

                double currentProg;
                lock (StateLock) {
                    currentProg = activeProgress;
                }
                UpdateProgress(appCtx, result.Succeeded ? 1.0 : currentProg, displayTitle, forceNotif: true, onProgress);
                return result;
            } catch (System.OperationCanceledException) {
                return new StudioBatchExportResult {
                    Preset = job.Preset,
                    OutputPath = job.OutputPath,
                    CompressionTier = job.CompressionTier,
                    IsCancelled = true,
                    Succeeded = false,
                    ErrorMessage = "Export cancelled."
                };
            } finally {
                linkedCts?.Dispose();
                EndExportSession(appCtx);
                ExportQueueGate.Release();
            }
        });
    }

    /// <summary>
    /// Enqueues a sequential batch of <see cref="StudioBatchExportJob"/> items on the service-owned worker.
    /// </summary>
    public static Task<List<StudioBatchExportResult>> EnqueueBatchExportAsync(
        Context context,
        CavernizeTrack track,
        IReadOnlyList<StudioBatchExportJob> jobs,
        Action<double> onProgress = null,
        string title = null,
        CancellationToken callerToken = default) {
        if (jobs == null || jobs.Count == 0) {
            return Task.FromResult(new List<StudioBatchExportResult>());
        }
        Context appCtx = context?.ApplicationContext ?? context ?? Application.Context;

        Dictionary<string, long> bytesByDir = new(StringComparer.Ordinal);
        for (int i = 0; i < jobs.Count; i++) {
            StudioBatchExportJob job = jobs[i];
            if (job == null) {
                continue;
            }
            string dir = !string.IsNullOrWhiteSpace(job.OutputPath)
                ? IOPath.GetDirectoryName(job.OutputPath)
                : appCtx?.FilesDir?.AbsolutePath;
            if (string.IsNullOrWhiteSpace(dir)) {
                dir = appCtx?.FilesDir?.AbsolutePath;
            }
            if (!string.IsNullOrWhiteSpace(dir)) {
                long est = EstimateJobBytes(track, job);
                bytesByDir[dir] = bytesByDir.TryGetValue(dir, out long prev) ? prev + est : est;
            }
        }
        foreach (KeyValuePair<string, long> kv in bytesByDir) {
            if (!CheckFreeSpacePreflight(kv.Key, kv.Value, out string spaceErr)) {
                AppLogger.Warn($"EnqueueBatchExportAsync storage preflight blocked: {spaceErr}");
                List<StudioBatchExportResult> failed = new(jobs.Count);
                for (int i = 0; i < jobs.Count; i++) {
                    StudioBatchExportJob job = jobs[i];
                    failed.Add(new StudioBatchExportResult {
                        Preset = job?.Preset ?? StudioExportPreset.EclipsaAudioIamf,
                        OutputPath = job?.OutputPath ?? string.Empty,
                        CompressionTier = job?.CompressionTier ?? StudioCompressionTier.MasterPcm,
                        Succeeded = false,
                        IsCancelled = false,
                        ErrorMessage = spaceErr
                    });
                }
                return Task.FromResult(failed);
            }
        }

        string displayTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : $"Batch Export ({jobs.Count} formats)";

        return Task.Run(async () => {
            await ExportQueueGate.WaitAsync().ConfigureAwait(false);
            CancellationTokenSource linkedCts = null;
            try {
                CancellationToken serviceToken = BeginExportSession(appCtx, displayTitle);
                linkedCts = callerToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(serviceToken, callerToken)
                    : null;
                CancellationToken effectiveToken = linkedCts?.Token ?? serviceToken;

                for (int i = 0; i < jobs.Count; i++) {
                    if (jobs[i] != null) {
                        PrepareJobEnvironment(appCtx, jobs[i]);
                    }
                }
                UpdateProgress(appCtx, 0.0, displayTitle, forceNotif: true, onProgress);

                List<StudioBatchExportResult> results = StudioBatchExporter.ExportBatch(
                    track,
                    jobs,
                    (idx, total, p) => {
                        double overall = total > 0 ? Math.Clamp((idx + p) / total, 0.0, 1.0) : p;
                        string stepTitle = $"{displayTitle} ({idx + 1}/{total})";
                        UpdateProgress(appCtx, overall, stepTitle, forceNotif: false, onProgress);
                    },
                    effectiveToken);

                UpdateProgress(appCtx, 1.0, displayTitle, forceNotif: true, onProgress);
                return results;
            } catch (System.OperationCanceledException) {
                return [];
            } finally {
                linkedCts?.Dispose();
                EndExportSession(appCtx);
                ExportQueueGate.Release();
            }
        });
    }

    /// <summary>Cancels the currently active export job/batch cleanly.</summary>
    public static void CancelActiveExport() {
        lock (StateLock) {
            try {
                activeExportCts?.Cancel();
            } catch {
                // Ignore if already disposed
            }
        }
    }

    /// <summary>
    /// Verifies available storage in <paramref name="outputDir"/> via <see cref="StatFs"/> is at least
    /// <c>2.2 * estimatedBytes + 512 MB</c>.
    /// </summary>
    public static bool CheckFreeSpacePreflight(string outputDir, long estimatedBytes, out string errorMsg) {
        errorMsg = string.Empty;
        try {
            string probe = outputDir;
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe)) {
                string parent = IOPath.GetDirectoryName(probe);
                if (string.Equals(parent, probe, StringComparison.Ordinal)) {
                    break;
                }
                probe = parent;
            }
            if (string.IsNullOrEmpty(probe) || !Directory.Exists(probe)) {
                errorMsg = "Export output directory is unavailable.";
                return false;
            }

            long clampedEst = Math.Max(0L, estimatedBytes);
            double scaled = clampedEst * 2.2;
            long requiredBytes = scaled >= long.MaxValue - PreflightOverheadBytes
                ? long.MaxValue
                : (long)Math.Ceiling(scaled) + PreflightOverheadBytes;

            using StatFs stat = new(probe);
            long availableBytes = stat.AvailableBytes;
            if (availableBytes < requiredBytes) {
                double availMb = availableBytes / (1024.0 * 1024.0);
                double reqMb = requiredBytes / (1024.0 * 1024.0);
                errorMsg = $"Insufficient storage: {availMb:0} MB free, {reqMb:0} MB required (2.2x + 512 MB safety margin).";
                return false;
            }
            return true;
        } catch (Exception ex) {
            AppLogger.Warn($"CheckFreeSpacePreflight fallback: {ex.Message}");
            errorMsg = $"Storage preflight check failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Atomically publishes a pending <see cref="MediaStore"/> item (<c>IS_PENDING = 0</c>) on success,
    /// or deletes both the pending MediaStore row and any staging temp file on cancel/ENOSPC/failure.
    /// </summary>
    public static Task<bool> CommitOrCleanupPendingMediaStoreAsync(
        Context context,
        Android.Net.Uri pendingUri,
        string tempFilePath,
        bool succeeded) => Task.Run(() => {
        ContentResolver resolver = context?.ContentResolver;
        if (!succeeded) {
            if (pendingUri != null && resolver != null) {
                try {
                    resolver.Delete(pendingUri, null, null);
                } catch {
                    // Best-effort MediaStore rollback
                }
            }
            if (!string.IsNullOrEmpty(tempFilePath)) {
                try {
                    if (File.Exists(tempFilePath)) {
                        File.Delete(tempFilePath);
                    }
                } catch {
                    // Best-effort temp cleanup
                }
            }
            return false;
        }

        if (pendingUri != null && resolver != null && OperatingSystem.IsAndroidVersionAtLeast(29)) {
            try {
                ContentValues values = new();
                values.Put(MediaStore.IMediaColumns.IsPending, 0);
                int rows = resolver.Update(pendingUri, values, null, null);
                return rows >= 0;
            } catch (Exception ex) {
                AppLogger.Warn($"CommitOrCleanupPendingMediaStoreAsync commit failed: {ex.Message}");
                return false;
            }
        }
        return string.IsNullOrEmpty(tempFilePath) || File.Exists(tempFilePath);
    });

    static long EstimateJobBytes(CavernizeTrack track, StudioBatchExportJob job) {
        int sr = track != null && track.SampleRate > 0 ? track.SampleRate : 48000;
        double durSec = track != null && track.Length > 0 && sr > 0
            ? track.Length / (double)sr
            : 180.0;
        int channels = job?.ComposableOptions != null
            ? job.ComposableOptions.BaseFormat switch {
                StudioBaseOutputFormat.Headphone3D => 2,
                StudioBaseOutputFormat.Cinema714 => 12,
                StudioBaseOutputFormat.DolbyAtmosAdm => Math.Max(12, track?.Renderer?.Objects?.Count ?? 12),
                StudioBaseOutputFormat.EclipsaIamf => 16,
                StudioBaseOutputFormat.Ambisonics360 => 16,
                _ => 2
            }
            : job?.Preset switch {
                StudioExportPreset.EclipsaAudioIamf => 16,
                StudioExportPreset.AmbisonicsHoa3rdOrder => 16,
                StudioExportPreset.AdmBwfItuBs2076 => Math.Max(12, track?.Renderer?.Objects?.Count ?? 12),
                StudioExportPreset.HybridNeuralDirAc714 => 12,
                StudioExportPreset.SpatialKaraokeInstrumental => 12,
                StudioExportPreset.LiveKaraokePerformanceMixdown => 12,
                StudioExportPreset.FlacAtmosHybridSpatialMaster => 12,
                _ => 2
            };
        int bytesPerSample = job != null && (int)job.BitDepth >= 24 ? 3 : 2;
        StudioCompressionTier tier = job?.ComposableOptions?.CompressionTier ?? job?.CompressionTier ?? StudioCompressionTier.MasterPcm;
        double bytesPerSec = tier switch {
            StudioCompressionTier.PortableLossy => 96000.0,
            StudioCompressionTier.LosslessCompressed => sr * channels * bytesPerSample * 0.65,
            _ => sr * channels * bytesPerSample
        };
        return Math.Max(4L * 1024L * 1024L, (long)Math.Ceiling(durSec * bytesPerSec * 1.15));
    }

    static CancellationToken BeginExportSession(Context appCtx, string title) {
        CancellationTokenSource cts;
        lock (StateLock) {
            activeExportCts?.Dispose();
            activeExportCts = new CancellationTokenSource(CheckpointTimeout);
            cts = activeExportCts;
            activeTitle = title;
            activeProgress = 0.0;
            isExportActive = true;
            pendingStop = false;
            serviceStartRequested = true;
            lastNotifTicks = 0;
        }
        TryStartForegroundServiceSafe(appCtx);
        return cts.Token;
    }

    static void EndExportSession(Context appCtx) {
        ExportMediaProcessingService svcToStop;
        int stopStartId;
        lock (StateLock) {
            isExportActive = false;
            activeProgress = 0.0;
            pendingStop = serviceStartRequested || activeServiceInstance != null;
            try {
                activeExportCts?.Dispose();
            } catch {
                // Ignore
            }
            activeExportCts = null;
            svcToStop = activeServiceInstance;
            stopStartId = lastStartId;
        }
        StopServiceGracefully(svcToStop, stopStartId);
    }

    static void PrepareJobEnvironment(Context appCtx, StudioBatchExportJob job) {
        if (string.IsNullOrWhiteSpace(job.FfmpegExecutablePath)) {
            string resolved = FFmpegInstallerService.ResolveExistingFFmpegPath(appCtx, null);
            if (!string.IsNullOrEmpty(resolved)) {
                job.FfmpegExecutablePath = resolved;
            }
        }
        if (job.ComposableOptions != null &&
            string.IsNullOrWhiteSpace(job.ComposableOptions.FfmpegExecutablePath) &&
            !string.IsNullOrWhiteSpace(job.FfmpegExecutablePath)) {
            job.ComposableOptions.FfmpegExecutablePath = job.FfmpegExecutablePath;
        }
        job.OnSigpipeShield ??= () => NativeProAudioBridge.InstallSigpipeShield();
        if (job.ComposableOptions != null && job.ComposableOptions.OnSigpipeShield == null) {
            job.ComposableOptions.OnSigpipeShield = job.OnSigpipeShield;
        }
    }

    static void UpdateProgress(
        Context appCtx,
        double progress,
        string label,
        bool forceNotif,
        Action<double> localCallback) {
        double clamped = Math.Clamp(progress, 0.0, 1.0);
        string titleSnapshot;
        ExportMediaProcessingService svc;
        bool active;
        lock (StateLock) {
            activeProgress = clamped;
            activeTitle = label ?? activeTitle;
            titleSnapshot = activeTitle;
            svc = activeServiceInstance;
            active = isExportActive;
        }
        try {
            localCallback?.Invoke(clamped);
        } catch {
            // Protect worker from caller callback exceptions
        }
        try {
            ExportProgress?.Invoke(clamped, titleSnapshot);
        } catch {
            // Protect worker from subscriber exceptions
        }

        long now = System.Environment.TickCount64;
        if (!forceNotif && now - Interlocked.Read(ref lastNotifTicks) < 250) {
            return;
        }
        Interlocked.Exchange(ref lastNotifTicks, now);

        if (svc != null && active) {
            try {
                svc.PostProgressNotification(appCtx, titleSnapshot, clamped);
            } catch {
                // Ignore notification update errors
            }
        }
    }

    static void TryStartForegroundServiceSafe(Context appCtx) {
        if (appCtx == null) {
            lock (StateLock) {
                if (activeServiceInstance == null) {
                    serviceStartRequested = false;
                }
            }
            return;
        }
        Intent intent = new(appCtx, typeof(ExportMediaProcessingService));
        intent.SetAction(ActionStartOrUpdate);
        try {
            bool started;
            if (OperatingSystem.IsAndroidVersionAtLeast(31)) {
                started = StartForegroundServiceApi31Safe(appCtx, intent);
            } else if (OperatingSystem.IsAndroidVersionAtLeast(26)) {
                appCtx.StartForegroundService(intent);
                started = true;
            } else {
                appCtx.StartService(intent);
                started = true;
            }
            if (!started) {
                lock (StateLock) {
                    if (activeServiceInstance == null) {
                        serviceStartRequested = false;
                    }
                }
            }
        } catch (Exception ex) {
            lock (StateLock) {
                if (activeServiceInstance == null) {
                    serviceStartRequested = false;
                }
            }
            AppLogger.Warn($"ExportMediaProcessingService.Start failed (continuing background task): {ex.Message}");
        }
    }

    [SupportedOSPlatform("android31.0")]
    static bool StartForegroundServiceApi31Safe(Context appCtx, Intent intent) {
        try {
            appCtx.StartForegroundService(intent);
            return true;
        } catch (ForegroundServiceStartNotAllowedException ex) {
            AppLogger.Warn($"ExportMediaProcessingService FGS start restricted by OS (continuing in-process): {ex.Message}");
            return false;
        }
    }

    static void StopServiceGracefully(ExportMediaProcessingService svc, int expectedStartId) {
        if (svc == null) {
            return;
        }
        new Handler(Looper.MainLooper).Post(() => {
            int startIdToStop;
            lock (StateLock) {
                if (isExportActive || !pendingStop || !ReferenceEquals(activeServiceInstance, svc)) {
                    return;
                }
                pendingStop = false;
                startIdToStop = lastStartId != 0 ? lastStartId : expectedStartId;
            }
            svc.StopForegroundCompat(removeNotification: true);
            svc.StopSelfCompat(startIdToStop);
        });
    }

    /// <inheritdoc/>
    public override IBinder OnBind(Intent intent) => null;

    /// <inheritdoc/>
    public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId) {
        bool isCancel = string.Equals(intent?.Action, ActionCancel, StringComparison.Ordinal);
        bool shouldStop;
        string title;
        double progress;
        lock (StateLock) {
            activeServiceInstance = this;
            lastStartId = startId;
            serviceStartRequested = false;
            if (isCancel) {
                isExportActive = false;
                pendingStop = true;
                try {
                    activeExportCts?.Cancel();
                } catch {
                    // Ignore if already disposed
                }
            }
            shouldStop = isCancel || intent == null || pendingStop || !isExportActive;
            title = activeTitle;
            progress = activeProgress;
        }

        EnsureNotificationChannel();
        Notification notif = BuildProgressNotification(title, progress);
        bool enteredForeground = TryEnterForeground(ExportNotificationId, notif);

        if (!enteredForeground || shouldStop) {
            if (enteredForeground) {
                StopForegroundCompat(removeNotification: true);
            }
            lock (StateLock) {
                if (!isExportActive) {
                    pendingStop = false;
                }
            }
            StopSelfCompat(startId);
            return StartCommandResult.NotSticky;
        }

        return StartCommandResult.NotSticky;
    }

    /// <inheritdoc/>
    public override void OnTaskRemoved(Intent rootIntent) {
        bool active;
        string title;
        double progress;
        int startId;
        lock (StateLock) {
            active = isExportActive;
            title = activeTitle;
            progress = activeProgress;
            startId = lastStartId;
        }
        if (active) {
            AppLogger.Info("ExportMediaProcessingService.OnTaskRemoved — draining active spatial export safely.");
            try {
                PostProgressNotification(this, title, progress);
            } catch {
                // Ignore
            }
        } else {
            StopForegroundCompat(removeNotification: true);
            StopSelfCompat(startId);
        }
        base.OnTaskRemoved(rootIntent);
    }

    /// <inheritdoc/>
    [SupportedOSPlatform("android34.0")]
    public override void OnTimeout(int startId) {
        if (OperatingSystem.IsAndroidVersionAtLeast(34)) {
            base.OnTimeout(startId);
        }
        Android.Content.PM.ForegroundService timeoutType = OperatingSystem.IsAndroidVersionAtLeast(35)
            ? Android.Content.PM.ForegroundService.TypeMediaProcessing
            : Android.Content.PM.ForegroundService.TypeShortService;
        HandleServiceTimeout(startId, timeoutType);
    }

    /// <inheritdoc/>
    [SupportedOSPlatform("android35.0")]
    public override void OnTimeout(int startId, Android.Content.PM.ForegroundService fgsType) {
        if (OperatingSystem.IsAndroidVersionAtLeast(35)) {
            base.OnTimeout(startId, fgsType);
        }
        HandleServiceTimeout(startId, fgsType);
    }

    void HandleServiceTimeout(int startId, Android.Content.PM.ForegroundService fgsType) {
        AppLogger.Warn($"ExportMediaProcessingService.OnTimeout(startId={startId}, fgsType={fgsType}) — checkpointing & stopping export cleanly.");
        lock (StateLock) {
            isExportActive = false;
            pendingStop = false;
        }
        CancelActiveExport();
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startId);
    }

    /// <inheritdoc/>
    public override void OnDestroy() {
        lock (StateLock) {
            if (ReferenceEquals(activeServiceInstance, this)) {
                activeServiceInstance = null;
                lastStartId = 0;
            }
            serviceStartRequested = false;
            pendingStop = false;
            isExportActive = false;
            try {
                activeExportCts?.Cancel();
            } catch {
                // Ignore if already disposed
            }
        }
        base.OnDestroy();
    }

    bool TryEnterForeground(int id, Notification notification) {
        try {
            if (OperatingSystem.IsAndroidVersionAtLeast(35)) {
                StartForeground(id, notification, Android.Content.PM.ForegroundService.TypeMediaProcessing);
            } else {
                StartForeground(id, notification);
            }
            return true;
        } catch (Exception ex) {
            if (OperatingSystem.IsAndroidVersionAtLeast(31) && ex is ForegroundServiceStartNotAllowedException) {
                AppLogger.Warn($"ExportMediaProcessingService.StartForeground blocked: {ex.Message}");
                return false;
            }
            AppLogger.Warn($"ExportMediaProcessingService.StartForeground failed: {ex.Message}");
            return false;
        }
    }

    void EnsureNotificationChannel() {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) {
            return;
        }
        NotificationManager nm = (NotificationManager)GetSystemService(NotificationService);
        if (nm == null) {
            return;
        }
        NotificationChannel ch = new(ChannelId, "Spatial Audio Export", NotificationImportance.Low) {
            Description = "Offline spatial mastering and encoding progress"
        };
        ch.SetShowBadge(false);
        nm.CreateNotificationChannel(ch);
    }

    void PostProgressNotification(Context ctx, string title, double progress) {
        lock (StateLock) {
            if (!isExportActive) {
                return;
            }
        }
        NotificationManager nm = (NotificationManager)(ctx?.GetSystemService(NotificationService) ?? GetSystemService(NotificationService));
        if (nm == null) {
            return;
        }
        Notification notif = BuildProgressNotification(title, progress);
        lock (StateLock) {
            if (!isExportActive) {
                return;
            }
            nm.Notify(ExportNotificationId, notif);
        }
    }

    Notification BuildProgressNotification(string title, double progress) {
        Intent openIntent = new(this, typeof(MainActivity));
        openIntent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        PendingIntentFlags piFlags = OperatingSystem.IsAndroidVersionAtLeast(23)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
            : PendingIntentFlags.UpdateCurrent;
        PendingIntent openPi = PendingIntent.GetActivity(this, ExportNotificationId, openIntent, piFlags);

        Intent cancelIntent = new(this, typeof(ExportMediaProcessingService));
        cancelIntent.SetAction(ActionCancel);
        PendingIntent cancelPi = PendingIntent.GetService(this, ExportNotificationId + 1, cancelIntent, piFlags);

        int pct = (int)Math.Round(Math.Clamp(progress, 0.0, 1.0) * 100.0);
        Notification.Builder b = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);

        b.SetSmallIcon(Resource.Drawable.cavern_logo)
            .SetContentTitle(string.IsNullOrWhiteSpace(title) ? "Exporting Spatial Audio" : title)
            .SetContentText($"{pct}%")
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetProgress(100, pct, pct == 0)
            .SetContentIntent(openPi);

        if (OperatingSystem.IsAndroidVersionAtLeast(31)) {
            b.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(23)) {
            Notification.Action cancelAct = new Notification.Action.Builder(
                Android.Graphics.Drawables.Icon.CreateWithResource(this, Resource.Drawable.cavern_logo),
                "Cancel",
                cancelPi).Build();
            b.AddAction(cancelAct);
        }
        return b.Build();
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
