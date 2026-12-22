#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Android.App;
using Android.Content;
using Android.OS;

using Cavern;
using Cavern.CavernSettings;
using Cavern.Channels;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Utilities;

using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.WorkerContracts;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

using Complex = Cavern.Utilities.Complex;
using IOPath = System.IO.Path;

namespace CavernizeAndroid.Worker;

/// <summary>
/// Isolated <c>:worker</c> Foreground Service executing heavy ONNX neural inference, FFmpeg transcoding,
/// <c>libtruehdd.so</c> decoding, offline Studio batch exports, raw stem extractions, and deep FFT diagnostics
/// under a 2600 MiB PSS firewall so LMKD kills or OOMs never affect <c>:main</c> real-time audio.
/// </summary>
[Service(
    Name = "hu.sbence.cavern.cavernize.Worker.CavernizeWorkerService",
    Process = ":worker",
    Exported = false,
    ForegroundServiceType = Android.Content.PM.ForegroundService.TypeMediaProcessing | Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class CavernizeWorkerService : Service {
    const int WorkerNotificationId = 9068;
    const string ChannelId = "cavernize_worker_jobs";
    const string WorkSubdir = "worker_jobs";
    const string OutputSubdir = "worker_outputs";
    const int ProgressEmitIntervalMs = 200;
    const int MaxIpcTextChars = 8192;
    const int MaxProcessLogChars = 32 * 1024;
    const long MaxStereoFloatBytes = 256L * 1024L * 1024L;

    readonly ConcurrentDictionary<string, CancellationTokenSource> activeJobs = new(StringComparer.Ordinal);
    readonly object stateLock = new();

    HandlerThread? ipcThread;
    WorkerIncomingHandler? incomingHandler;
    Messenger? messenger;
    AndroidWorkerMemoryProbe? memoryProbe;
    NativeOnnxRuntimeBridge? onnxBridge;
    NeuralTrackCacheService? neuralTrackCache;
    int lastStartId;
    bool disposed;

    /// <inheritdoc/>
    public override void OnCreate() {
        base.OnCreate();
        AppLogger.Initialize(this, processTag: "worker");

        ipcThread = new HandlerThread("CavernizeWorkerIpc");
        ipcThread.Start();
        Looper looper = ipcThread.Looper ?? Looper.MainLooper!;
        incomingHandler = new WorkerIncomingHandler(this, looper);
        messenger = new Messenger(incomingHandler);
        memoryProbe = new AndroidWorkerMemoryProbe(this);

        EnsureNotificationChannel();
        AppLogger.Info("WORKER", "CavernizeWorkerService created on :worker process.");
    }

    /// <inheritdoc/>
    public override IBinder? OnBind(Intent? intent) => messenger?.Binder;

    /// <inheritdoc/>
    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) {
        lock (stateLock) {
            lastStartId = startId;
        }
        if (intent != null) {
            EnsureNotificationChannel();
            using Notification notif = BuildWorkerNotification();
            if (!TryEnterForeground(WorkerNotificationId, notif)) {
                StopSelfCompat(startId);
            }
        }
        return StartCommandResult.NotSticky;
    }

    bool TryEnterForeground(int id, Notification notification) {
        try {
            if (OperatingSystem.IsAndroidVersionAtLeast(35)) {
                StartForeground(
                    id,
                    notification,
                    Android.Content.PM.ForegroundService.TypeMediaProcessing | Android.Content.PM.ForegroundService.TypeDataSync);
            } else if (OperatingSystem.IsAndroidVersionAtLeast(29)) {
                StartForeground(id, notification, Android.Content.PM.ForegroundService.TypeDataSync);
            } else {
                StartForeground(id, notification);
            }
            return true;
        } catch (Exception ex) {
            if (OperatingSystem.IsAndroidVersionAtLeast(31) && ex is ForegroundServiceStartNotAllowedException) {
                AppLogger.Warn("WORKER", $"CavernizeWorkerService.StartForeground blocked: {ex.Message}");
                return false;
            }
            AppLogger.Warn("WORKER", $"CavernizeWorkerService.StartForeground failed: {ex.Message}");
            return false;
        }
    }

    Notification BuildWorkerNotification() {
        Notification.Builder builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        string title = AndroidStrings.Active["PipelineStageExporting"];
        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, "PipelineStageExporting", StringComparison.Ordinal)) {
            title = "Cavernize Worker";
        }
        builder.SetSmallIcon(Resource.Drawable.cavern_logo)
            .SetContentTitle("Cavernize")
            .SetContentText(title)
            .SetOngoing(true);
        return builder.Build();
    }

    /// <inheritdoc/>
    [SupportedOSPlatform("android34.0")]
    public override void OnTimeout(int startId) {
        if (OperatingSystem.IsAndroidVersionAtLeast(34)) {
            base.OnTimeout(startId);
        }
        HandleWorkerTimeout(startId, "OnTimeout(API34)");
    }

    /// <inheritdoc/>
    [SupportedOSPlatform("android35.0")]
    public override void OnTimeout(int startId, Android.Content.PM.ForegroundService fgsType) {
        if (OperatingSystem.IsAndroidVersionAtLeast(35)) {
            base.OnTimeout(startId, fgsType);
        }
        HandleWorkerTimeout(startId, $"OnTimeout(API35,{fgsType})");
    }

    /// <inheritdoc/>
    public override void OnDestroy() {
        lock (stateLock) {
            disposed = true;
        }
        CancelAllActiveJobs();
        try {
            onnxBridge?.Dispose();
        } catch {
            // Best-effort cleanup
        }
        onnxBridge = null;
        neuralTrackCache = null;

        try {
            ipcThread?.QuitSafely();
            if (ipcThread != null && !ReferenceEquals(Java.Lang.Thread.CurrentThread(), ipcThread)) {
                ipcThread.Join(1500);
            }
        } catch {
            // Ignore
        }
        try {
            messenger?.Dispose();
        } catch {
            // Ignore
        }
        messenger = null;
        try {
            incomingHandler?.Dispose();
        } catch {
            // Ignore
        }
        incomingHandler = null;

        try {
            ipcThread?.Dispose();
        } catch {
            // Ignore
        }
        ipcThread = null;
        base.OnDestroy();
    }

    void HandleWorkerTimeout(int startId, string source) {
        AppLogger.Warn("WORKER", $"CavernizeWorkerService.{source} (startId={startId}) — cancelling active jobs and stopping cleanly.");
        CancelAllActiveJobs();
        StopForegroundCompat(removeNotification: true);
        StopSelfCompat(startId);
    }

    void CancelAllActiveJobs() {
        foreach (KeyValuePair<string, CancellationTokenSource> kv in activeJobs) {
            try {
                kv.Value.Cancel();
            } catch {
                // Ignore
            }
        }
    }

    void HandleIncomingMessage(Message msg) {
        try {
            switch (msg.What) {
                case WorkerIpcProtocol.MsgExecuteJob: {
                    Messenger? replyTo = msg.ReplyTo;
                    WorkerJobRequest request;
                    ParcelFileDescriptor? inputFd = null;
                    ParcelFileDescriptor? outputFd = null;
                    Bundle? clonedBundle = null;
                    try {
                        request = WorkerIpcProtocol.ReadExecuteJobRequest(msg, out inputFd, out outputFd, out clonedBundle);
                    } catch (Exception ex) {
                        WorkerIpcProtocol.CloseAndDisposeQuiet(inputFd);
                        WorkerIpcProtocol.CloseAndDisposeQuiet(outputFd);
                        WorkerIpcProtocol.CloseAndDisposeSharedMemoryQuiet(clonedBundle);
                        AppLogger.Error("WORKER", "Failed to parse MsgExecuteJob", ex);
                        string fallbackJobId = ClampIpcText(msg.Data?.GetString(WorkerIpcProtocol.KeyJobId), 128);
                        if (replyTo != null && !string.IsNullOrEmpty(fallbackJobId)) {
                            SendTerminalResult(replyTo, new WorkerJobResult(
                                fallbackJobId,
                                WorkerJobStatus.Failed,
                                null,
                                ClampOptionalIpcText($"Invalid MsgExecuteJob payload: {ex.Message}"),
                                CapturePssMb()));
                        }
                        return;
                    }

                    CancellationTokenSource jobCts = new();
                    if (!activeJobs.TryAdd(request.JobId, jobCts)) {
                        jobCts.Dispose();
                        WorkerIpcProtocol.CloseAndDisposeQuiet(inputFd);
                        WorkerIpcProtocol.CloseAndDisposeQuiet(outputFd);
                        WorkerIpcProtocol.CloseAndDisposeSharedMemoryQuiet(clonedBundle);
                        SendTerminalResult(replyTo, new WorkerJobResult(
                            request.JobId,
                            WorkerJobStatus.Failed,
                            request.OutputPath,
                            ClampOptionalIpcText($"Duplicate active JobId '{request.JobId}'."),
                            CapturePssMb()));
                        return;
                    }

                    _ = Task.Run(() => ExecuteJobInWorkerAsync(request, replyTo, inputFd, outputFd, clonedBundle, jobCts));
                    break;
                }

                case WorkerIpcProtocol.MsgCancelJob: {
                    string? jobId = msg.Data?.GetString(WorkerIpcProtocol.KeyJobId);
                    if (!string.IsNullOrWhiteSpace(jobId) && activeJobs.TryGetValue(jobId, out CancellationTokenSource? cts)) {
                        try {
                            cts.Cancel();
                        } catch {
                            // Ignore if already disposed
                        }
                    }
                    break;
                }

                case WorkerIpcProtocol.MsgWorkerHealth: {
                    Messenger? replyTo = msg.ReplyTo;
                    if (replyTo != null) {
                        MemoryProbeReading reading = (memoryProbe ?? new AndroidWorkerMemoryProbe(this)).CaptureReading();
                        double safePssMb = double.IsFinite(reading.ProcessPssMb) ? Math.Round(reading.ProcessPssMb, 2) : -1.0;
                        double safeAvailMb = double.IsFinite(reading.AvailableSystemRamMb) ? Math.Round(reading.AvailableSystemRamMb, 2) : -1.0;
                        string healthJson = JsonSerializer.Serialize(new {
                            pid = Android.OS.Process.MyPid(),
                            processPssMb = safePssMb,
                            availableSystemRamMb = safeAvailMb,
                            source = reading.Source,
                            activeJobs = activeJobs.Count
                        });
                        TrySendReply(replyTo, WorkerIpcProtocol.BuildWorkerHealthMessage(healthJson));
                    }
                    break;
                }
            }
        } catch (Exception ex) {
            AppLogger.Error("WORKER", "Unhandled exception in HandleIncomingMessage", ex);
        }
    }

    async Task ExecuteJobInWorkerAsync(
        WorkerJobRequest request,
        Messenger? replyTo,
        ParcelFileDescriptor? inputFd,
        ParcelFileDescriptor? outputFd,
        Bundle? dataBundle,
        CancellationTokenSource jobCts) {
        double peakPssMb = CapturePssMb();
        long lastProgressTicks = 0L;
        double lastReportedProgress = -1.0;

        void EmitProgress(WorkerJobStatus status, double progress, string? message) {
            double clamped = Math.Clamp(progress, 0.0, 1.0);
            double curPss = CapturePssMb();
            if (curPss > peakPssMb) {
                peakPssMb = curPss;
            }
            long nowTicks = System.Environment.TickCount64;
            bool majorDelta = Math.Abs(clamped - lastReportedProgress) >= 0.02 || status != WorkerJobStatus.Running;
            if (!majorDelta && (nowTicks - Volatile.Read(ref lastProgressTicks)) < ProgressEmitIntervalMs) {
                return;
            }
            Volatile.Write(ref lastProgressTicks, nowTicks);
            lastReportedProgress = clamped;

            if (replyTo != null) {
                try {
                    TrySendReply(replyTo, WorkerIpcProtocol.BuildJobProgressMessage(
                        new WorkerJobProgress(request.JobId, status, clamped, ClampOptionalIpcText(message), curPss)));
                } catch (Exception ex) {
                    AppLogger.Warn("WORKER", $"EmitProgress failed for '{request.JobId}': {ex.Message}");
                }
            }
        }

        string safeJobId = SanitizeJobId(request.JobId);
        string cacheBase = CacheDir?.AbsolutePath ?? IOPath.GetTempPath();
        string sessionTempDir = IOPath.Combine(cacheBase, WorkSubdir, safeJobId);
        string persistentOutputDir = IOPath.Combine(cacheBase, OutputSubdir, safeJobId);
        string fallbackOutputDir = outputFd == null ? persistentOutputDir : sessionTempDir;
        List<string> extraCleanupDirs = [];
        WorkerJobResult terminalResult;
        try {
            CancellationToken token = jobCts.Token;
            token.ThrowIfCancellationRequested();

            double governorCapMb = request.MaxMemoryMb is > 0
                ? Math.Min(request.MaxMemoryMb.Value, WorkerMemoryBudgetGuard.HardCeilingMb)
                : WorkerMemoryBudgetGuard.HardCeilingMb;
            double estAdditionalMb = EstimateAdditionalMemoryMb(request);
            MemoryGateDecision preflight = AndroidWorkerMemoryProbe.EvaluateGate(
                this,
                WorkerMemoryGate.PreCreateSession,
                estAdditionalMb,
                governorCapMb);
            if (!double.IsNaN(preflight.ProjectedPssMb) && preflight.ProjectedPssMb > peakPssMb) {
                peakPssMb = Math.Max(peakPssMb, CapturePssMb());
            }
            if (!preflight.Allowed) {
                AppLogger.Warn("WORKER", $"Job {request.JobId} ({request.Kind}) blocked at PreCreateSession: {preflight.Reason}");
                terminalResult = new WorkerJobResult(
                    request.JobId,
                    WorkerJobStatus.AbortedLowMemory,
                    request.OutputPath,
                    ClampOptionalIpcText(preflight.Reason),
                    peakPssMb);
                SendTerminalResult(replyTo, terminalResult);
                return;
            }

            EmitProgress(WorkerJobStatus.Running, 0.0, $"Starting {request.Kind}...");

            string effectiveInputPath = ResolveEffectiveInputPath(request, inputFd, sessionTempDir, token);
            string? resolvedOutPath = await Task.Run(() => request.Kind switch {
                WorkerJobKind.NeuralInference => ExecuteNeuralInference(
                    request, effectiveInputPath, sessionTempDir, dataBundle, governorCapMb,
                    (p, m) => EmitProgress(WorkerJobStatus.Running, p, m), token),
                WorkerJobKind.FfmpegTranscode => ExecuteFfmpegTranscode(
                    request, effectiveInputPath, fallbackOutputDir,
                    (p, m) => EmitProgress(WorkerJobStatus.Running, p, m), token),
                WorkerJobKind.TrueHdDecode => ExecuteTrueHdDecode(
                    request, outputFd, effectiveInputPath, sessionTempDir, extraCleanupDirs,
                    (p, m) => EmitProgress(WorkerJobStatus.Running, p, m), token),
                WorkerJobKind.StudioBatchExport => ExecuteStudioBatchExport(
                    request, effectiveInputPath, sessionTempDir, fallbackOutputDir,
                    (p, m) => EmitProgress(WorkerJobStatus.Running, p, m), token),
                WorkerJobKind.StemExtraction => ExecuteStemExtraction(
                    request, effectiveInputPath, sessionTempDir, fallbackOutputDir,
                    (p, m) => EmitProgress(WorkerJobStatus.Running, p, m), token),
                WorkerJobKind.DeepFftAnalysis => ExecuteDeepFftAnalysis(
                    request, safeJobId, effectiveInputPath, sessionTempDir, fallbackOutputDir, dataBundle, governorCapMb,
                    (p, m) => EmitProgress(WorkerJobStatus.Running, p, m), token),
                _ => throw new NotSupportedException($"Unsupported WorkerJobKind '{request.Kind}'.")
            }, token).ConfigureAwait(false);

            if (outputFd != null && !string.IsNullOrWhiteSpace(resolvedOutPath) && File.Exists(resolvedOutPath)) {
                WorkerIpcProtocol.CopyFileToFd(resolvedOutPath, outputFd, token);
            }

            peakPssMb = Math.Max(peakPssMb, CapturePssMb());
            EmitProgress(WorkerJobStatus.Completed, 1.0, $"{request.Kind} complete");
            string? reportedOutPath = (outputFd != null && string.IsNullOrWhiteSpace(request.OutputPath))
                ? null
                : (resolvedOutPath ?? request.OutputPath);
            terminalResult = new WorkerJobResult(
                request.JobId,
                WorkerJobStatus.Completed,
                reportedOutPath,
                null,
                peakPssMb);
        } catch (System.OperationCanceledException) {
            peakPssMb = Math.Max(peakPssMb, CapturePssMb());
            terminalResult = new WorkerJobResult(
                request.JobId,
                WorkerJobStatus.Cancelled,
                request.OutputPath,
                "Worker job cancelled.",
                peakPssMb);
        } catch (Exception ex) when (ex is InsufficientMemoryException || ex is OutOfMemoryException) {
            peakPssMb = Math.Max(peakPssMb, CapturePssMb());
            AppLogger.Warn("WORKER", $"Job {request.JobId} ({request.Kind}) aborted due to memory ceiling: {ex.Message}");
            terminalResult = new WorkerJobResult(
                request.JobId,
                WorkerJobStatus.AbortedLowMemory,
                request.OutputPath,
                ClampOptionalIpcText(ex.Message),
                peakPssMb);
        } catch (Exception ex) {
            peakPssMb = Math.Max(peakPssMb, CapturePssMb());
            AppLogger.Error("WORKER", $"Job {request.JobId} ({request.Kind}) failed", ex);
            terminalResult = new WorkerJobResult(
                request.JobId,
                WorkerJobStatus.Failed,
                request.OutputPath,
                ClampOptionalIpcText(ex.Message),
                peakPssMb);
        } finally {
            activeJobs.TryRemove(request.JobId, out _);
            try {
                jobCts.Dispose();
            } catch {
                // Ignore
            }
            WorkerIpcProtocol.CloseAndDisposeQuiet(inputFd);
            WorkerIpcProtocol.CloseAndDisposeQuiet(outputFd);
            WorkerIpcProtocol.CloseAndDisposeSharedMemoryQuiet(dataBundle);
            TryDeleteDirectoryQuiet(sessionTempDir);
            foreach (string cleanupDir in extraCleanupDirs) {
                TrueHDDecoderService.CleanupWorkDirectory(cleanupDir);
            }
        }

        SendTerminalResult(replyTo, terminalResult);
    }

    string? ExecuteNeuralInference(
        WorkerJobRequest request,
        string effectiveInputPath,
        string sessionTempDir,
        Bundle? dataBundle,
        double governorCapMb,
        Action<double, string> onProgress,
        CancellationToken token) {
        if (!OnnxRuntimeInstallerService.IsRuntimeInstalled(this)) {
            throw new FileNotFoundException("ONNX Runtime is not bundled in NativeLibraryDir.",
                OnnxRuntimeInstallerService.GetManagedLibraryPath(this));
        }

        EnsureWxNativeDirPath(OnnxRuntimeInstallerService.GetManagedLibraryPath(this), "libonnxruntime.so");
        NativeOnnxRuntimeBridge bridge = GetOrCreateOnnxBridge();
        NeuralTrackCacheService cache = GetOrCreateNeuralTrackCache();
        NeuralPipelineOrchestrator orchestrator = new(bridge, bridge, cache);

        float[] mixLeft;
        float[] mixRight;
        int sampleRate;

        if (WorkerIpcProtocol.TryReadSharedPcmFloats(dataBundle, out SharedPcmFrameDescriptor desc, out float[] interleaved)) {
            sampleRate = desc.SampleRate;
            SplitInterleavedStereo(interleaved, desc.Channels, desc.Frames, out mixLeft, out mixRight);
        } else {
            string ffmpegPath = ResolveWxFfmpegPath(required: false);
            (mixLeft, mixRight, sampleRate) = DecodeFileToStereoFloat(effectiveInputPath, ffmpegPath, sessionTempDir, governorCapMb, token);
        }

        MemoryGateDecision postEpGate = AndroidWorkerMemoryProbe.EvaluateGate(
            this,
            WorkerMemoryGate.PostExecutionProviderInit,
            estimatedAdditionalMb: 0.0,
            governorCapMb: governorCapMb);
        if (!postEpGate.Allowed) {
            throw new InsufficientMemoryException(postEpGate.Reason);
        }

        NeuralPipelineGoal goal = ParseEnumParam(request.Parameters, "goal", NeuralPipelineGoal.StemSeparation);
        NeuralExecutionProvider provider = ParseEnumParam(request.Parameters, "provider", NeuralExecutionProvider.Auto);
        if (provider == NeuralExecutionProvider.Cpu) {
            MemoryGateDecision cpuGate = AndroidWorkerMemoryProbe.EvaluateGate(
                this,
                WorkerMemoryGate.PreCpuFallbackEscalation,
                estimatedAdditionalMb: EstimateAdditionalMemoryMb(request),
                governorCapMb: governorCapMb);
            if (!cpuGate.Allowed) {
                throw new InsufficientMemoryException(cpuGate.Reason);
            }
        }

        NeuralAudioConfig config = new() {
            PreferredProvider = provider,
            OrchestrationMode = ParseEnumParam(request.Parameters, "orchestrationMode", NeuralOrchestrationMode.Auto),
            ActiveStemModelId = GetParam(request.Parameters, "modelId", NeuralModelCatalog.DefaultStemModelId),
            TrackCacheEnabled = ParseBoolParam(request.Parameters, "trackCacheEnabled", defaultValue: true)
        };

        FileInfo? fi = File.Exists(effectiveInputPath) ? new FileInfo(effectiveInputPath) : null;
        string sourceKey = GetParam(request.Parameters, "sourceTrackKey", effectiveInputPath);
        string? displayTitle = GetOptionalParam(request.Parameters, "displayTitle");
        string? artistName = GetOptionalParam(request.Parameters, "artistName");
        bool forceReextract = ParseBoolParam(request.Parameters, "forceReextract", defaultValue: false);

        (NeuralSeparatedTrack separated, float rtf, bool fromCache) = orchestrator.ExecuteTrackPipeline(
            sourceTrackKey: sourceKey,
            fileSizeBytes: fi?.Length ?? 0L,
            lastModifiedTicks: fi?.LastWriteTimeUtc.Ticks ?? 0L,
            mixLeft: mixLeft,
            mixRight: mixRight,
            sampleRate: sampleRate,
            goal: goal,
            config: config,
            derivedFromLosslessTwin: false,
            onProgress: onProgress,
            token: token,
            displayTitle: displayTitle,
            artistName: artistName,
            forceReextract: forceReextract);

        string? outPath = request.OutputPath;
        if (!string.IsNullOrWhiteSpace(outPath)) {
            string? outDir = IOPath.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(outDir)) {
                Directory.CreateDirectory(outDir);
            }
            string summaryJson = JsonSerializer.Serialize(new {
                sampleRate = separated.SampleRate,
                stemCount = separated.Stems?.Count ?? 0,
                stems = separated.Stems?.Select(s => s.Name).ToArray() ?? Array.Empty<string>(),
                realTimeFactor = rtf,
                fromCache
            });
            File.WriteAllText(outPath, summaryJson, Encoding.UTF8);
        }

        return outPath;
    }

    string ExecuteFfmpegTranscode(
        WorkerJobRequest request,
        string effectiveInputPath,
        string fallbackOutputDir,
        Action<double, string> onProgress,
        CancellationToken token) {
        string ffmpegPath = ResolveWxFfmpegPath(required: true);
        string outPath = !string.IsNullOrWhiteSpace(request.OutputPath)
            ? request.OutputPath
            : IOPath.Combine(fallbackOutputDir, "ffmpeg_out.wav");
        string? outDir = IOPath.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir)) {
            Directory.CreateDirectory(outDir);
        }

        double durationSec = ParseDoubleParam(request.Parameters, "durationSeconds", 0.0);
        string? explicitArgs = GetOptionalParam(request.Parameters, "arguments");
        string args = !string.IsNullOrWhiteSpace(explicitArgs)
            ? explicitArgs
            : $"-y -hide_banner -i \"{effectiveInputPath}\" -vn -c:a pcm_s24le -rf64 auto -f wav \"{outPath}\"";

        ProcessStartInfo psi = new() {
            FileName = ffmpegPath,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        FFmpegInstallerService.ConfigureProcessStartInfo(psi, ffmpegPath);

        object bufLock = new();
        StringBuilder outSb = new();
        StringBuilder errSb = new();
        using ManualResetEventSlim outDone = new(false);
        using ManualResetEventSlim errDone = new(false);
        using System.Diagnostics.Process? proc = System.Diagnostics.Process.Start(psi);
        if (proc == null) {
            throw new InvalidOperationException($"Failed to start W^X FFmpeg binary '{ffmpegPath}'.");
        }

        proc.OutputDataReceived += (_, e) => {
            if (e.Data == null) {
                outDone.Set();
            } else {
                AppendCappedLine(outSb, bufLock, e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) => {
            if (e.Data == null) {
                errDone.Set();
                return;
            }
            AppendCappedLine(errSb, bufLock, e.Data);
            if (durationSec > 0.0) {
                Match tm = Regex.Match(e.Data, @"time=(\d+):(\d+):(\d+(?:\.\d+)?)");
                if (tm.Success &&
                    int.TryParse(tm.Groups[1].Value, out int h) &&
                    int.TryParse(tm.Groups[2].Value, out int m) &&
                    double.TryParse(tm.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double s)) {
                    double cur = h * 3600.0 + m * 60.0 + s;
                    double prog = Math.Clamp(cur / durationSec, 0.0, 0.99);
                    onProgress(prog, $"FFmpeg: {prog:0%}");
                }
            }
        };

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        while (!proc.WaitForExit(150)) {
            if (token.IsCancellationRequested) {
                try {
                    proc.Kill(entireProcessTree: true);
                } catch {
                    // Best-effort kill
                }
                try { proc.WaitForExit(1000); } catch { }
                if (!outDone.Wait(1000)) {
                    try { proc.CancelOutputRead(); } catch { }
                    outDone.Wait(200);
                }
                if (!errDone.Wait(1000)) {
                    try { proc.CancelErrorRead(); } catch { }
                    errDone.Wait(200);
                }
                TryDeleteFileQuiet(outPath);
                token.ThrowIfCancellationRequested();
            }
        }
        proc.WaitForExit();
        if (!outDone.Wait(2000)) {
            try { proc.CancelOutputRead(); } catch { }
            outDone.Wait(250);
        }
        if (!errDone.Wait(2000)) {
            try { proc.CancelErrorRead(); } catch { }
            errDone.Wait(250);
        }

        string stdout;
        string stderr;
        lock (bufLock) {
            stdout = outSb.ToString().Trim();
            stderr = errSb.ToString().Trim();
        }
        AppLogger.LogFFmpeg(ffmpegPath, args, proc.ExitCode, stdout, stderr);

        if (proc.ExitCode != 0) {
            TryDeleteFileQuiet(outPath);
            throw new InvalidOperationException($"FFmpeg transcode exited with code {proc.ExitCode}.");
        }
        return outPath;
    }

    string ExecuteTrueHdDecode(
        WorkerJobRequest request,
        ParcelFileDescriptor? outputFd,
        string effectiveInputPath,
        string sessionTempDir,
        List<string> extraCleanupDirs,
        Action<double, string> onProgress,
        CancellationToken token) {
        string truehddPath = ResolveWxTruehddPath();
        string ffmpegPath = ResolveWxFfmpegPath(required: false);
        int trackIndex = ParseIntParam(request.Parameters, "trackIndex", 0);
        int? forcedPresentation = TryParseIntParam(request.Parameters, "forcedPresentation");

        using AudioFile audioFile = OpenAudioFileWithFfmpegFallback(effectiveInputPath, ffmpegPath, sessionTempDir, out string? tempWavPath, token);
        try {
            CavernizeTrack sourceTrack = SelectTrack(audioFile, trackIndex);
            TrueHDDecodeResult decoded = TrueHDDecoderService.DecodeTrack(
                this,
                sourceTrack,
                effectiveInputPath,
                ffmpegPath,
                truehddPath,
                forcedPresentation,
                onProgress,
                token);
            bool cleanupInsideFinally = false;
            try {
                if (!string.IsNullOrWhiteSpace(request.OutputPath)) {
                    cleanupInsideFinally = !string.Equals(request.OutputPath, decoded.DecodedEntryPath, StringComparison.Ordinal);
                    if (cleanupInsideFinally) {
                        string? outDir = IOPath.GetDirectoryName(request.OutputPath);
                        if (!string.IsNullOrEmpty(outDir)) {
                            Directory.CreateDirectory(outDir);
                        }
                        if (decoded.HasAtmos && IOPath.GetExtension(decoded.DecodedEntryPath).Equals(".atmos", StringComparison.OrdinalIgnoreCase)) {
                            string srcDir = IOPath.GetDirectoryName(decoded.DecodedEntryPath) ?? string.Empty;
                            string srcStem = IOPath.GetFileNameWithoutExtension(decoded.DecodedEntryPath);
                            string dstStem = IOPath.GetFileNameWithoutExtension(request.OutputPath);
                            foreach (string companion in Directory.GetFiles(srcDir, srcStem + ".atmos*")) {
                                string suffix = IOPath.GetFileName(companion)[srcStem.Length..];
                                File.Copy(companion, IOPath.Combine(outDir ?? srcDir, dstStem + suffix), overwrite: true);
                            }
                        } else {
                            File.Copy(decoded.DecodedEntryPath, request.OutputPath, overwrite: true);
                        }
                        return request.OutputPath;
                    }
                    return decoded.DecodedEntryPath;
                }

                if (outputFd != null && !string.IsNullOrEmpty(decoded.SessionDirectory)) {
                    extraCleanupDirs.Add(decoded.SessionDirectory);
                }
                return decoded.DecodedEntryPath;
            } catch {
                cleanupInsideFinally = true;
                throw;
            } finally {
                decoded.DecodedTrack?.Dispose();
                if (cleanupInsideFinally) {
                    TrueHDDecoderService.CleanupWorkDirectory(decoded.SessionDirectory);
                }
            }
        } finally {
            TryDeleteFileQuiet(tempWavPath);
        }
    }

    string ExecuteStudioBatchExport(
        WorkerJobRequest request,
        string effectiveInputPath,
        string sessionTempDir,
        string fallbackOutputDir,
        Action<double, string> onProgress,
        CancellationToken token) {
        string ffmpegPath = ResolveWxFfmpegPath(required: false);
        string truehddPath = TruehddInstallerService.ResolveExistingTruehddPath(this, null);
        int trackIndex = ParseIntParam(request.Parameters, "trackIndex", 0);

        using AudioFile audioFile = OpenAudioFileWithFfmpegFallback(effectiveInputPath, ffmpegPath, sessionTempDir, out string? tempWavPath, token);
        TrueHDDecodeResult? thdDecoded = null;
        try {
            CavernizeTrack track = SelectTrack(audioFile, trackIndex);
            if (track.Codec == Codec.TrueHD && !string.IsNullOrEmpty(truehddPath) && File.Exists(truehddPath)) {
                EnsureWxNativeDirPath(truehddPath, TruehddInstallerService.BundledLibraryFileName);
                thdDecoded = TrueHDDecoderService.DecodeTrack(
                    this,
                    track,
                    effectiveInputPath,
                    ffmpegPath,
                    truehddPath,
                    forcedPresentation: null,
                    (p, msg) => onProgress(p * 0.25, msg),
                    token);
                track = thdDecoded.DecodedTrack;
            }

            StudioBatchExportJob job = new() {
                TrackName = GetParam(request.Parameters, "trackName", IOPath.GetFileNameWithoutExtension(effectiveInputPath) ?? "Cavernize_Master"),
                Preset = ParseEnumParam(request.Parameters, "preset", StudioExportPreset.PersonalizedLosslessBinaural),
                OutputPath = !string.IsNullOrWhiteSpace(request.OutputPath)
                    ? request.OutputPath
                    : IOPath.Combine(fallbackOutputDir, "studio_export.wav"),
                BitDepth = ParseEnumParam(request.Parameters, "bitDepth", BitDepth.Int24),
                TruePeakCeilingDbtp = (float)ParseDoubleParam(request.Parameters, "truePeakCeilingDbtp", -1.0),
                CompressionTier = ParseEnumParam(request.Parameters, "compressionTier", StudioCompressionTier.MasterPcm),
                UseDolbyAtmosAdmSubset = ParseBoolParam(request.Parameters, "useDolbyAtmosAdmSubset", defaultValue: true),
                HoaOrder = ParseIntParam(request.Parameters, "hoaOrder", 3),
                DynamicChoreoMode = ParseEnumParam(request.Parameters, "dynamicChoreoMode", Cavern.Spatial.SpatialChoreoMode.Off),
                FfmpegExecutablePath = ffmpegPath
            };

            if (OnnxRuntimeInstallerService.IsRuntimeInstalled(this)) {
                NativeOnnxRuntimeBridge bridge = GetOrCreateOnnxBridge();
                NeuralTrackCacheService cache = GetOrCreateNeuralTrackCache();
                job.NeuralRuntime = bridge;
                job.NeuralOrchestrator = new NeuralPipelineOrchestrator(bridge, bridge, cache);
            }

            StudioBatchExportResult result = StudioBatchExporter.ExportSingle(
                track,
                job,
                p => onProgress(thdDecoded != null ? 0.25 + p * 0.75 : p, $"Exporting: {p:0%}"),
                token);
            if (result.IsCancelled) {
                throw new System.OperationCanceledException(result.ErrorMessage);
            }
            if (!result.Succeeded) {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Studio batch export failed."
                    : result.ErrorMessage);
            }
            return result.OutputPath;
        } finally {
            if (thdDecoded != null) {
                try { thdDecoded.DecodedTrack?.Dispose(); } catch { }
                TrueHDDecoderService.CleanupWorkDirectory(thdDecoded.SessionDirectory);
            }
            TryDeleteFileQuiet(tempWavPath);
        }
    }

    string ExecuteStemExtraction(
        WorkerJobRequest request,
        string effectiveInputPath,
        string sessionTempDir,
        string fallbackOutputDir,
        Action<double, string> onProgress,
        CancellationToken token) {
        string ffmpegPath = ResolveWxFfmpegPath(required: false);
        string truehddPath = TruehddInstallerService.ResolveExistingTruehddPath(this, null);
        int trackIndex = ParseIntParam(request.Parameters, "trackIndex", 0);

        using AudioFile audioFile = OpenAudioFileWithFfmpegFallback(effectiveInputPath, ffmpegPath, sessionTempDir, out string? tempWavPath, token);
        TrueHDDecodeResult? thdDecoded = null;
        try {
            CavernizeTrack track = SelectTrack(audioFile, trackIndex);
            if (track.Codec == Codec.TrueHD && !string.IsNullOrEmpty(truehddPath) && File.Exists(truehddPath)) {
                EnsureWxNativeDirPath(truehddPath, TruehddInstallerService.BundledLibraryFileName);
                thdDecoded = TrueHDDecoderService.DecodeTrack(
                    this,
                    track,
                    effectiveInputPath,
                    ffmpegPath,
                    truehddPath,
                    forcedPresentation: null,
                    (p, msg) => onProgress(p * 0.25, msg),
                    token);
                track = thdDecoded.DecodedTrack;
            }

            string outputDir = !string.IsNullOrWhiteSpace(request.OutputPath)
                ? request.OutputPath
                : IOPath.Combine(fallbackOutputDir, "stems");
            Directory.CreateDirectory(outputDir);

            BitDepth bitDepth = ParseEnumParam(request.Parameters, "bitDepth", BitDepth.Int24);
            bool exportTrajectory = ParseBoolParam(request.Parameters, "exportTrajectoryJson", defaultValue: true);
            IReadOnlyList<int> selectedIndices = ParseIntListParam(request.Parameters, "selectedIndices");

            StemExtractionResult extraction = StemExtractor.ExtractRawStems(
                track,
                outputDir,
                bitDepth,
                selectedIndices,
                exportTrajectory,
                (p, msg) => onProgress(thdDecoded != null ? 0.25 + p * 0.75 : p, msg),
                token);
            return extraction.TrajectoryJsonPath ?? extraction.CreatedFiles.FirstOrDefault() ?? outputDir;
        } finally {
            if (thdDecoded != null) {
                try { thdDecoded.DecodedTrack?.Dispose(); } catch { }
                TrueHDDecoderService.CleanupWorkDirectory(thdDecoded.SessionDirectory);
            }
            TryDeleteFileQuiet(tempWavPath);
        }
    }

    string ExecuteDeepFftAnalysis(
        WorkerJobRequest request,
        string safeJobId,
        string effectiveInputPath,
        string sessionTempDir,
        string fallbackOutputDir,
        Bundle? dataBundle,
        double governorCapMb,
        Action<double, string> onProgress,
        CancellationToken token) {
        float[] mono;
        int sampleRate;

        if (WorkerIpcProtocol.TryReadSharedPcmFloats(dataBundle, out SharedPcmFrameDescriptor desc, out float[] interleaved)) {
            sampleRate = desc.SampleRate;
            mono = DownmixToMono(interleaved, desc.Channels, desc.Frames);
        } else {
            string ffmpegPath = ResolveWxFfmpegPath(required: false);
            (float[] l, float[] r, int sr) = DecodeFileToStereoFloat(effectiveInputPath, ffmpegPath, sessionTempDir, governorCapMb, token);
            sampleRate = sr;
            mono = new float[l.Length];
            for (int i = 0; i < l.Length; i++) {
                mono[i] = 0.5f * (l[i] + r[i]);
            }
        }

        int fftSize = Math.Clamp(ParseIntParam(request.Parameters, "fftSize", 4096), 256, 32768);
        int pow2 = 1;
        while ((pow2 << 1) <= fftSize) {
            pow2 <<= 1;
        }
        fftSize = pow2;

        int hopSize = Math.Max(128, fftSize / 2);
        int halfBins = fftSize / 2;
        double[] avgSpectrum = new double[halfBins];
        float[] window = new float[fftSize];
        int windowCount = 0;

        using ThreadSafeFFTCache fftCache = new(fftSize);
        if (mono.Length > 0 && mono.Length < fftSize) {
            Array.Clear(window, 0, fftSize);
            for (int i = 0; i < mono.Length; i++) {
                float hann = 0.5f * (1f - MathF.Cos((2f * MathF.PI * i) / Math.Max(1, mono.Length - 1)));
                window[i] = mono[i] * hann;
            }
            Complex[] spectrum = Measurements.FFT(window, fftCache);
            for (int b = 0; b < halfBins; b++) {
                avgSpectrum[b] += spectrum[b].Magnitude;
            }
            windowCount = 1;
        } else {
            int totalWindows = Math.Max(1, (mono.Length - fftSize) / hopSize + 1);
            for (int pos = 0; pos + fftSize <= mono.Length; pos += hopSize) {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < fftSize; i++) {
                    float hann = 0.5f * (1f - MathF.Cos((2f * MathF.PI * i) / (fftSize - 1)));
                    window[i] = mono[pos + i] * hann;
                }
                Complex[] spectrum = Measurements.FFT(window, fftCache);
                for (int b = 0; b < halfBins; b++) {
                    avgSpectrum[b] += spectrum[b].Magnitude;
                }
                windowCount++;
                if ((windowCount & 15) == 0) {
                    onProgress(Math.Clamp(windowCount / (double)totalWindows, 0.0, 0.95), $"FFT analysis: {windowCount}/{totalWindows}");
                }
            }
        }

        double peakMagnitude = 0.0;
        int peakBin = 0;
        double weightedFreqSum = 0.0;
        double magSum = 0.0;
        double binHz = sampleRate / (double)fftSize;
        if (windowCount > 0) {
            double invCount = 1.0 / windowCount;
            for (int b = 0; b < halfBins; b++) {
                double mag = avgSpectrum[b] * invCount;
                if (mag > peakMagnitude) {
                    peakMagnitude = mag;
                    peakBin = b;
                }
                weightedFreqSum += (b * binHz) * mag;
                magSum += mag;
            }
        }

        double centroidHz = magSum > 1e-12 ? weightedFreqSum / magSum : 0.0;
        double peakFrequencyHz = peakBin * binHz;

        string outPath = !string.IsNullOrWhiteSpace(request.OutputPath)
            ? request.OutputPath
            : IOPath.Combine(fallbackOutputDir, $"{safeJobId}_fft.json");
        string? outDir = IOPath.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(outDir)) {
            Directory.CreateDirectory(outDir);
        }

        string json = JsonSerializer.Serialize(new {
            sampleRate,
            fftSize,
            windowCount,
            peakFrequencyHz = Math.Round(peakFrequencyHz, 2),
            peakMagnitude = Math.Round(peakMagnitude, 6),
            spectralCentroidHz = Math.Round(centroidHz, 2)
        });
        File.WriteAllText(outPath, json, Encoding.UTF8);
        return outPath;
    }

    string ResolveEffectiveInputPath(
        WorkerJobRequest request,
        ParcelFileDescriptor? inputFd,
        string sessionTempDir,
        CancellationToken token) {
        if (inputFd == null) {
            return request.InputPath;
        }
        if (!string.IsNullOrWhiteSpace(request.InputPath) && File.Exists(request.InputPath)) {
            return request.InputPath;
        }
        string ext = IOPath.GetExtension(request.InputPath);
        if (string.IsNullOrWhiteSpace(ext)) {
            ext = ".bin";
        }
        string stagedPath = IOPath.Combine(sessionTempDir, $"input{ext}");
        WorkerIpcProtocol.CopyFdToFile(inputFd, stagedPath, token);
        return stagedPath;
    }

    AudioFile OpenAudioFileWithFfmpegFallback(string inputPath, string ffmpegPath, string sessionTempDir, out string? tempWavPath, CancellationToken token) {
        tempWavPath = null;
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath)) {
            throw new FileNotFoundException("Worker input audio file not found.", inputPath);
        }
        try {
            return new AudioFile(inputPath);
        } catch (NotSupportedException) when (!string.IsNullOrEmpty(ffmpegPath) && File.Exists(ffmpegPath)) {
            string wavDir = !string.IsNullOrWhiteSpace(sessionTempDir)
                ? sessionTempDir
                : IOPath.Combine(CacheDir?.AbsolutePath ?? IOPath.GetTempPath(), WorkSubdir);
            string wavPath = IOPath.Combine(wavDir, $"dec_{Guid.NewGuid():N}.wav");
            Directory.CreateDirectory(wavDir);
            ProcessStartInfo psi = new() {
                FileName = ffmpegPath,
                Arguments = $"-y -hide_banner -i \"{inputPath}\" -vn -c:a pcm_f32le -rf64 auto -f wav \"{wavPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            try {
                (int exitCode, _, string stderr) = FFmpegInstallerService.RunProcessSafe(psi, timeoutMs: 120000);
                token.ThrowIfCancellationRequested();
                if (exitCode != 0 || !File.Exists(wavPath)) {
                    TryDeleteFileQuiet(wavPath);
                    throw new InvalidOperationException($"FFmpeg fallback decode failed (exit={exitCode}): {stderr}");
                }
                AudioFile wavFile = new(wavPath);
                tempWavPath = wavPath;
                return wavFile;
            } catch {
                TryDeleteFileQuiet(wavPath);
                throw;
            }
        }
    }

    static CavernizeTrack SelectTrack(AudioFile file, int trackIndex) {
        if (file.Tracks.Count == 0) {
            throw new InvalidOperationException("No audio tracks found in input file.");
        }
        if (trackIndex >= 0 && trackIndex < file.Tracks.Count && file.Tracks[trackIndex].Supported) {
            return file.Tracks[trackIndex];
        }
        CavernizeTrack? supported = file.Tracks.FirstOrDefault(t => t.Supported);
        return supported ?? file.Tracks[0];
    }

    (float[] Left, float[] Right, int SampleRate) DecodeFileToStereoFloat(
        string inputPath,
        string ffmpegPath,
        string sessionTempDir,
        double governorCapMb,
        CancellationToken token) {
        using AudioFile file = OpenAudioFileWithFfmpegFallback(inputPath, ffmpegPath, sessionTempDir, out string? tempWavPath, token);
        TrueHDDecodeResult? thdDecoded = null;
        try {
            CavernizeTrack track = SelectTrack(file, 0);
            if (track.Codec == Codec.TrueHD) {
                string truehddPath = ResolveWxTruehddPath();
                thdDecoded = TrueHDDecoderService.DecodeTrack(
                    this,
                    track,
                    inputPath,
                    ffmpegPath,
                    truehddPath,
                    forcedPresentation: null,
                    (_, _) => { },
                    token);
                track = thdDecoded.DecodedTrack;
            }

            int sampleRate = track.SampleRate > 0 ? track.SampleRate : Listener.DefaultSampleRate;
            long totalLength = track.Length > 0 ? track.Length : sampleRate * 300L;
            long maxFrames = MaxStereoFloatBytes / (2L * sizeof(float));
            if (totalLength > maxFrames) {
                double reqMb = (totalLength * 2.0 * sizeof(float)) / (1024.0 * 1024.0);
                throw new InsufficientMemoryException(
                    $"Decoded stereo float PCM ({reqMb:F1} MiB) exceeds 256 MiB worker limit.");
            }
            double estimatedAdditionalMb = (totalLength * 2.0 * sizeof(float)) / (1024.0 * 1024.0);
            MemoryGateDecision gate = AndroidWorkerMemoryProbe.EvaluateGate(
                this,
                WorkerMemoryGate.PreCreateSession,
                estimatedAdditionalMb,
                governorCapMb);
            if (!gate.Allowed) {
                throw new InsufficientMemoryException(gate.Reason);
            }

            int len = (int)totalLength;

            using ListenerContext.Scope listenerScope = new ListenerContext().EnterScope();
            Listener.EnvironmentSize = new Vector3(10f, 7f, 10f);
            Listener.HeadphoneVirtualizer = false;
            Listener.ReplaceChannels(ChannelPrototype.ToLayout([ReferenceChannel.FrontLeft, ReferenceChannel.FrontRight]));

            const int blockFrames = 1024;
            Listener listener = new(false) {
                SampleRate = sampleRate,
                UpdateRate = blockFrames,
                AudioQuality = QualityModes.Perfect,
                MaximumSources = 256,
                LFESeparation = true,
                Normalizer = 0f
            };
            track.Attach(listener, new UpmixingSettings(false));

            float[] left = new float[len];
            float[] right = new float[len];
            int stride = Math.Max(2, Listener.Channels.Length);
            int written = 0;
            while (written < len) {
                token.ThrowIfCancellationRequested();
                float[] rendered = listener.Render(1);
                int avail = Math.Min(blockFrames, len - written);
                for (int s = 0; s < avail; s++) {
                    int baseIdx = s * stride;
                    left[written + s] = Math.Clamp(rendered[baseIdx], -1f, 1f);
                    right[written + s] = Math.Clamp(rendered[baseIdx + 1], -1f, 1f);
                }
                written += avail;
            }
            return (left, right, sampleRate);
        } finally {
            if (thdDecoded != null) {
                try { thdDecoded.DecodedTrack?.Dispose(); } catch { }
                TrueHDDecoderService.CleanupWorkDirectory(thdDecoded.SessionDirectory);
            }
            TryDeleteFileQuiet(tempWavPath);
        }
    }

    string ResolveWxFfmpegPath(bool required) {
        string path = FFmpegInstallerService.ResolveExistingFFmpegPath(this, null);
        if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
            EnsureWxNativeDirPath(path, FFmpegInstallerService.BundledLibraryFileName);
            return path;
        }
        if (required) {
            throw new FileNotFoundException("Bundled W^X libffmpeg.so not found in NativeLibraryDir.");
        }
        return string.Empty;
    }

    string ResolveWxTruehddPath() {
        string path = TruehddInstallerService.ResolveExistingTruehddPath(this, null);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) {
            throw new FileNotFoundException(AndroidStrings.Active["TruehdBinaryNotInstalled"], path);
        }
        EnsureWxNativeDirPath(path, TruehddInstallerService.BundledLibraryFileName);
        return path;
    }

    void EnsureWxNativeDirPath(string resolvedPath, string expectedLibName) {
        string nativeDir = ApplicationInfo?.NativeLibraryDir ?? string.Empty;
        if (string.IsNullOrEmpty(nativeDir)) {
            throw new InvalidOperationException(
                $"W^X verification failed: NativeLibraryDir is null or empty while validating '{expectedLibName}'.");
        }
        string fullResolved = IOPath.GetFullPath(resolvedPath);
        string fullNative = IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(nativeDir)) + IOPath.DirectorySeparatorChar;
        if (!fullResolved.StartsWith(fullNative, StringComparison.Ordinal)) {
            throw new UnauthorizedAccessException(
                $"W^X violation: '{expectedLibName}' resolved outside NativeLibraryDir ('{fullResolved}').");
        }
    }

    NativeOnnxRuntimeBridge GetOrCreateOnnxBridge() {
        lock (stateLock) {
            if (disposed) {
                throw new ObjectDisposedException(nameof(CavernizeWorkerService));
            }
            return onnxBridge ??= new NativeOnnxRuntimeBridge(this);
        }
    }

    NeuralTrackCacheService GetOrCreateNeuralTrackCache() {
        lock (stateLock) {
            return neuralTrackCache ??= new NeuralTrackCacheService(this);
        }
    }

    double CapturePssMb() {
        try {
            MemoryProbeReading r = (memoryProbe ?? new AndroidWorkerMemoryProbe(this)).CaptureReading();
            return double.IsFinite(r.ProcessPssMb) ? r.ProcessPssMb : 0.0;
        } catch {
            return 0.0;
        }
    }

    static double EstimateAdditionalMemoryMb(WorkerJobRequest request) {
        if (request.Parameters != null &&
            request.Parameters.TryGetValue("estimatedMemoryMb", out string? rawEst) &&
            double.TryParse(rawEst, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            parsed > 0.0) {
            return parsed;
        }
        return request.Kind switch {
            WorkerJobKind.NeuralInference => 512.0,
            WorkerJobKind.StudioBatchExport => 256.0,
            WorkerJobKind.StemExtraction => 192.0,
            WorkerJobKind.TrueHdDecode => 128.0,
            WorkerJobKind.FfmpegTranscode => 96.0,
            WorkerJobKind.DeepFftAnalysis => 64.0,
            _ => 64.0
        };
    }

    static void SplitInterleavedStereo(float[] interleaved, int channels, int frames, out float[] left, out float[] right) {
        left = new float[frames];
        right = new float[frames];
        if (channels == 1) {
            Array.Copy(interleaved, left, frames);
            Array.Copy(interleaved, right, frames);
            return;
        }
        for (int f = 0; f < frames; f++) {
            int idx = f * channels;
            left[f] = interleaved[idx];
            right[f] = interleaved[idx + 1];
        }
    }

    static float[] DownmixToMono(float[] interleaved, int channels, int frames) {
        float[] mono = new float[frames];
        if (channels <= 1) {
            Array.Copy(interleaved, mono, frames);
            return mono;
        }
        float invCh = 1.0f / channels;
        for (int f = 0; f < frames; f++) {
            float sum = 0f;
            int baseIdx = f * channels;
            for (int c = 0; c < channels; c++) {
                sum += interleaved[baseIdx + c];
            }
            mono[f] = sum * invCh;
        }
        return mono;
    }

    static void SendTerminalResult(Messenger? replyTo, WorkerJobResult result) {
        if (replyTo == null) {
            return;
        }
        try {
            WorkerJobResult safeResult = new(
                result.JobId,
                result.Status,
                ClampOptionalIpcText(result.OutputPath, 4096),
                ClampOptionalIpcText(result.ErrorMessage),
                result.PeakPssMb);
            TrySendReply(replyTo, WorkerIpcProtocol.BuildJobResultMessage(safeResult));
        } catch (Exception ex) {
            AppLogger.Warn("WORKER", $"SendTerminalResult failed for job '{result.JobId}': {ex.Message}");
            try {
                WorkerJobResult fallback = new(
                    ClampIpcText(result.JobId, 128),
                    result.Status == WorkerJobStatus.Completed ? WorkerJobStatus.Failed : result.Status,
                    null,
                    "Worker reply truncated/failed.",
                    result.PeakPssMb);
                TrySendReply(replyTo, WorkerIpcProtocol.BuildJobResultMessage(fallback));
            } catch {
                // Ignore last-resort reply failure
            }
        }
    }

    static string SanitizeJobId(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return "job_" + Guid.NewGuid().ToString("N")[..12];
        }
        StringBuilder sb = new(Math.Min(raw.Length, 64));
        foreach (char ch in raw) {
            if (sb.Length >= 64) {
                break;
            }
            if ((ch >= 'A' && ch <= 'Z') ||
                (ch >= 'a' && ch <= 'z') ||
                (ch >= '0' && ch <= '9') ||
                ch == '_' ||
                ch == '-') {
                sb.Append(ch);
            }
        }
        return sb.Length > 0 ? sb.ToString() : "job_" + Guid.NewGuid().ToString("N")[..12];
    }

    static string ClampIpcText(string? text, int maxChars = MaxIpcTextChars) {
        if (string.IsNullOrEmpty(text)) {
            return string.Empty;
        }
        return text.Length <= maxChars ? text : text[..maxChars];
    }

    static string? ClampOptionalIpcText(string? text, int maxChars = MaxIpcTextChars) {
        if (text == null) {
            return null;
        }
        return text.Length <= maxChars ? text : text[..maxChars];
    }

    static void AppendCappedLine(StringBuilder sb, object bufLock, string line, int maxChars = MaxProcessLogChars) {
        lock (bufLock) {
            if (sb.Length >= maxChars) {
                int drop = Math.Min(sb.Length, maxChars / 2);
                sb.Remove(0, drop);
            }
            int remaining = maxChars - sb.Length;
            if (line.Length + 1 <= remaining) {
                sb.AppendLine(line);
            } else if (remaining > 1) {
                sb.Append(line, 0, remaining - 1).Append('\n');
            }
        }
    }

    static void TrySendReply(Messenger replyTo, Message message) {
        try {
            replyTo.Send(message);
        } catch (RemoteException ex) {
            AppLogger.Warn("WORKER", $"Reply Messenger disconnected: {ex.Message}");
        } catch (Exception ex) {
            AppLogger.Warn("WORKER", $"Reply Messenger send failed: {ex.Message}");
        } finally {
            try {
                message.Dispose();
            } catch {
                // Ignore
            }
        }
    }

    void EnsureNotificationChannel() {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) {
            return;
        }
        try {
            if (GetSystemService(NotificationService) is NotificationManager nm) {
                NotificationChannel ch = new(ChannelId, "Background Audio Processing", NotificationImportance.Low) {
                    Description = "Isolated worker processing for neural separation, FFmpeg, and exports"
                };
                ch.SetShowBadge(false);
                nm.CreateNotificationChannel(ch);
            }
        } catch {
            // Best-effort channel init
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
            try { StopSelf(); } catch { }
        }
    }

    static string GetParam(IReadOnlyDictionary<string, string>? parameters, string key, string fallback) =>
        parameters != null && parameters.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : fallback;

    static string? GetOptionalParam(IReadOnlyDictionary<string, string>? parameters, string key) =>
        parameters != null && parameters.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : null;

    static int ParseIntParam(IReadOnlyDictionary<string, string>? parameters, string key, int fallback) =>
        parameters != null && parameters.TryGetValue(key, out string? val) &&
        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : fallback;

    static int? TryParseIntParam(IReadOnlyDictionary<string, string>? parameters, string key) =>
        parameters != null && parameters.TryGetValue(key, out string? val) &&
        int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : null;

    static double ParseDoubleParam(IReadOnlyDictionary<string, string>? parameters, string key, double fallback) =>
        parameters != null && parameters.TryGetValue(key, out string? val) &&
        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : fallback;

    static bool ParseBoolParam(IReadOnlyDictionary<string, string>? parameters, string key, bool defaultValue) =>
        parameters != null && parameters.TryGetValue(key, out string? val) && bool.TryParse(val, out bool parsed)
            ? parsed
            : defaultValue;

    static TEnum ParseEnumParam<TEnum>(IReadOnlyDictionary<string, string>? parameters, string key, TEnum fallback)
        where TEnum : struct, Enum =>
        parameters != null && parameters.TryGetValue(key, out string? val) && Enum.TryParse(val, ignoreCase: true, out TEnum parsed)
            ? parsed
            : fallback;

    static IReadOnlyList<int> ParseIntListParam(IReadOnlyDictionary<string, string>? parameters, string key) {
        if (parameters == null || !parameters.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw)) {
            return Array.Empty<int>();
        }
        List<int> list = [];
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)) {
                list.Add(idx);
            }
        }
        return list;
    }

    static void TryDeleteFileQuiet(string? path) {
        try {
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
                File.Delete(path);
            }
        } catch {
            // Best-effort cleanup
        }
    }

    static void TryDeleteDirectoryQuiet(string? dir) {
        try {
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) {
                Directory.Delete(dir, recursive: true);
            }
        } catch {
            // Best-effort cleanup
        }
    }

    sealed class WorkerIncomingHandler : Handler {
        readonly WeakReference<CavernizeWorkerService> ownerRef;

        public WorkerIncomingHandler(CavernizeWorkerService owner, Looper looper) : base(looper) {
            ownerRef = new WeakReference<CavernizeWorkerService>(owner);
        }

        public override void HandleMessage(Message msg) {
            if (ownerRef.TryGetTarget(out CavernizeWorkerService? owner)) {
                owner.HandleIncomingMessage(msg);
            }
        }
    }
}
