#nullable enable

using System.Collections.Concurrent;

using Android.Content;
using Android.OS;

using Cavernize.Logic.WorkerContracts;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Worker;

/// <summary>
/// <c>:main</c>-process coordinator implementing <see cref="IWorkerExecutionHost"/> over Binder
/// <see cref="Messenger"/> with lazy <c>BindService</c>, <see cref="IBinder.IDeathRecipient"/> LMKD
/// recovery, &lt;64 KiB control-payload enforcement, and zero impact on <c>:main</c> RT audio.
/// </summary>
public sealed class WorkerJobCoordinator : IWorkerExecutionHost, IDisposable {
    static readonly TimeSpan BindTimeout = TimeSpan.FromSeconds(8);
    static readonly TimeSpan CancelGraceTimeout = TimeSpan.FromMilliseconds(2500);
    static readonly object SharedLock = new();

    static WorkerJobCoordinator? sharedInstance;

    readonly Context appContext;
    readonly SemaphoreSlim bindGate = new(1, 1);
    readonly object connLock = new();
    readonly ConcurrentDictionary<string, PendingJobState> pendingJobs = new(StringComparer.Ordinal);
    readonly WorkerServiceConnection serviceConnection;
    readonly WorkerDeathRecipient deathRecipient;
    readonly HandlerThread replyThread;
    readonly ClientReplyHandler replyHandler;
    readonly Messenger replyMessenger;

    Messenger? workerMessenger;
    IBinder? linkedBinder;
    TaskCompletionSource<Messenger>? pendingConnectTcs;
    bool serviceBoundRequested;
    bool disposed;

    /// <summary>Returns the process-wide shared <see cref="WorkerJobCoordinator"/> for <paramref name="context"/>.</summary>
    public static WorkerJobCoordinator GetShared(Context context) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        lock (SharedLock) {
            if (sharedInstance == null || sharedInstance.disposed) {
                sharedInstance = new WorkerJobCoordinator(context);
            }
            return sharedInstance;
        }
    }

    WorkerJobCoordinator(Context context) {
        appContext = context.ApplicationContext ?? context;
        serviceConnection = new WorkerServiceConnection(this);
        deathRecipient = new WorkerDeathRecipient(this);

        replyThread = new HandlerThread("CavernizeWorkerClientIpc");
        replyThread.Start();
        Looper looper = replyThread.Looper ?? Looper.MainLooper!;
        replyHandler = new ClientReplyHandler(this, looper);
        replyMessenger = new Messenger(replyHandler);
    }

    /// <inheritdoc/>
    public bool IsWorkerConnected {
        get {
            lock (connLock) {
                return !disposed && workerMessenger != null && workerMessenger.Binder?.IsBinderAlive == true;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<WorkerJobResult> ExecuteJobAsync(
        WorkerJobRequest request,
        IProgress<WorkerJobProgress>? progress = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.JobId)) {
            throw new ArgumentException("WorkerJobRequest.JobId cannot be null or whitespace.", nameof(request));
        }
        if (disposed) {
            throw new ObjectDisposedException(nameof(WorkerJobCoordinator));
        }

        // Enforce strict <64 KiB Binder control-message cap up front.
        _ = WorkerIpcProtocol.SerializeControlPayload(request);

        PendingJobState jobState = new(request.JobId, request.OutputPath, progress);
        if (!pendingJobs.TryAdd(request.JobId, jobState)) {
            throw new InvalidOperationException($"A worker job with JobId '{request.JobId}' is already in flight.");
        }

        if (cancellationToken.CanBeCanceled) {
            jobState.CancelRegistration = cancellationToken.Register(() => OnCallerCancelledJob(request.JobId, jobState));
        }

        try {
            cancellationToken.ThrowIfCancellationRequested();
            Messenger target = await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);

            using Message msg = WorkerIpcProtocol.BuildExecuteJobMessage(request, replyTo: replyMessenger);
            RemoteException? sendEx = null;
            lock (jobState.DispatchLock) {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.CompareExchange(ref jobState.Dispatched, 1, 0) != 0) {
                    throw new System.OperationCanceledException(cancellationToken);
                }
                try {
                    target.Send(msg);
                } catch (RemoteException ex) {
                    sendEx = ex;
                }
            }
            if (sendEx != null) {
                HandleWorkerDeath("Worker RemoteException during MsgExecuteJob: " + sendEx.Message);
            }

            return await jobState.Tcs.Task.ConfigureAwait(false);
        } catch (System.OperationCanceledException) {
            jobState.Tcs.TrySetResult(new WorkerJobResult(
                request.JobId,
                WorkerJobStatus.Cancelled,
                request.OutputPath,
                "Job cancelled before dispatch.",
                jobState.LastPssMb));
            return await jobState.Tcs.Task.ConfigureAwait(false);
        } finally {
            pendingJobs.TryRemove(request.JobId, out _);
            jobState.Dispose();
        }
    }

    /// <inheritdoc/>
    public async Task CancelJobAsync(string jobId, CancellationToken cancellationToken = default) {
        if (string.IsNullOrWhiteSpace(jobId) || disposed) {
            return;
        }
        Messenger? target;
        lock (connLock) {
            target = workerMessenger;
        }
        if (target == null || target.Binder?.IsBinderAlive != true) {
            return;
        }

        await Task.Run(() => {
            cancellationToken.ThrowIfCancellationRequested();
            using Message msg = WorkerIpcProtocol.BuildCancelJobMessage(jobId, replyTo: replyMessenger);
            try {
                target.Send(msg);
            } catch (RemoteException ex) {
                HandleWorkerDeath("Worker RemoteException during MsgCancelJob: " + ex.Message);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose() {
        bool shouldUnbind;
        lock (connLock) {
            if (disposed) {
                return;
            }
            disposed = true;
            UnlinkDeathRecipientLocked();
            workerMessenger = null;
            pendingConnectTcs?.TrySetCanceled();
            pendingConnectTcs = null;
            shouldUnbind = serviceBoundRequested;
            serviceBoundRequested = false;
        }

        FailAllPendingJobs(WorkerJobStatus.Cancelled, "WorkerJobCoordinator disposed.");

        if (shouldUnbind) {
            SafeUnbindService();
        }

        try {
            replyThread.QuitSafely();
            if (!ReferenceEquals(Java.Lang.Thread.CurrentThread(), replyThread)) {
                replyThread.Join(1500);
            }
        } catch {
            // Ignore
        }
        try {
            replyMessenger.Dispose();
        } catch {
            // Ignore
        }
        try {
            replyHandler.Dispose();
        } catch {
            // Ignore
        }
        try {
            replyThread.Dispose();
        } catch {
            // Ignore
        }
        serviceConnection.Dispose();
        deathRecipient.Dispose();
        bindGate.Dispose();
    }

    async Task<Messenger> EnsureConnectedAsync(CancellationToken cancellationToken) {
        lock (connLock) {
            if (disposed) {
                throw new ObjectDisposedException(nameof(WorkerJobCoordinator));
            }
            if (workerMessenger != null && workerMessenger.Binder?.IsBinderAlive == true) {
                return workerMessenger;
            }
        }

        await bindGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            TaskCompletionSource<Messenger> connectTcs;
            bool shouldIssueBind = false;
            lock (connLock) {
                if (disposed) {
                    throw new ObjectDisposedException(nameof(WorkerJobCoordinator));
                }
                if (workerMessenger != null && workerMessenger.Binder?.IsBinderAlive == true) {
                    return workerMessenger;
                }
                if (pendingConnectTcs == null || pendingConnectTcs.Task.IsCompleted) {
                    pendingConnectTcs = new TaskCompletionSource<Messenger>(TaskCreationOptions.RunContinuationsAsynchronously);
                    shouldIssueBind = true;
                }
                connectTcs = pendingConnectTcs;
            }

            if (shouldIssueBind) {
                using Intent intent = new(appContext, typeof(CavernizeWorkerService));
                bool bound = appContext.BindService(intent, serviceConnection, Bind.AutoCreate);
                bool unbindBecauseDisposed = false;
                lock (connLock) {
                    if (bound && disposed) {
                        serviceBoundRequested = false;
                        unbindBecauseDisposed = true;
                    } else {
                        serviceBoundRequested = bound;
                    }
                }
                if (unbindBecauseDisposed) {
                    SafeUnbindService();
                    throw new ObjectDisposedException(nameof(WorkerJobCoordinator));
                }
                if (!bound) {
                    InvalidOperationException bindErr = new("Context.BindService returned false for CavernizeWorkerService (:worker).");
                    lock (connLock) {
                        pendingConnectTcs?.TrySetException(bindErr);
                        pendingConnectTcs = null;
                    }
                    throw bindErr;
                }
            }

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(BindTimeout);
            try {
                return await connectTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            } catch (System.OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                CleanupPendingConnectAndUnbind(connectTcs);
                throw new TimeoutException($"Timed out after {BindTimeout.TotalSeconds:0}s waiting for :worker service binding.");
            } catch (System.OperationCanceledException) {
                CleanupPendingConnectAndUnbind(connectTcs);
                throw;
            }
        } finally {
            bindGate.Release();
        }
    }

    void CleanupPendingConnectAndUnbind(TaskCompletionSource<Messenger> connectTcs) {
        bool shouldUnbind = false;
        lock (connLock) {
            if (ReferenceEquals(pendingConnectTcs, connectTcs)) {
                pendingConnectTcs.TrySetCanceled();
                pendingConnectTcs = null;
                UnlinkDeathRecipientLocked();
                workerMessenger = null;
                shouldUnbind = serviceBoundRequested;
                serviceBoundRequested = false;
            }
        }
        if (shouldUnbind) {
            SafeUnbindService();
        }
    }

    void SafeUnbindService() {
        try {
            appContext.UnbindService(serviceConnection);
        } catch {
            // Service may already be unbound or dead
        }
    }

    void OnServiceConnectedInternal(IBinder? service) {
        if (service == null) {
            bool shouldUnbind;
            lock (connLock) {
                pendingConnectTcs?.TrySetException(new InvalidOperationException("CavernizeWorkerService returned null IBinder."));
                pendingConnectTcs = null;
                shouldUnbind = serviceBoundRequested;
                serviceBoundRequested = false;
            }
            if (shouldUnbind) {
                SafeUnbindService();
            }
            return;
        }

        Messenger? connectedMessenger = null;
        TaskCompletionSource<Messenger>? tcsToComplete = null;
        bool shouldUnbindOnLinkFailure = false;
        bool linkFailed = false;
        lock (connLock) {
            if (disposed) {
                return;
            }
            UnlinkDeathRecipientLocked();
            try {
                service.LinkToDeath(deathRecipient, 0);
                linkedBinder = service;
            } catch (RemoteException ex) {
                AppLogger.Warn("WORKER", $"LinkToDeath failed (worker already dead): {ex.Message}");
                workerMessenger = null;
                pendingConnectTcs?.TrySetException(ex);
                pendingConnectTcs = null;
                shouldUnbindOnLinkFailure = serviceBoundRequested;
                serviceBoundRequested = false;
                linkFailed = true;
            }

            if (!linkFailed) {
                connectedMessenger = new Messenger(service);
                workerMessenger = connectedMessenger;
                tcsToComplete = pendingConnectTcs;
                pendingConnectTcs = null;
            }
        }
        if (linkFailed) {
            if (shouldUnbindOnLinkFailure) {
                SafeUnbindService();
            }
            return;
        }

        AppLogger.Info("WORKER", "Connected to :worker CavernizeWorkerService Messenger.");
        if (connectedMessenger != null) {
            tcsToComplete?.TrySetResult(connectedMessenger);
        }
    }

    void OnServiceDisconnectedInternal() {
        HandleWorkerDeath("CavernizeWorkerService disconnected (:worker Binder lost)");
    }

    void OnBinderDiedInternal() {
        HandleWorkerDeath("Worker process died (:worker LMKD/crash)");
    }

    void OnBindingDiedInternal() {
        HandleWorkerDeath("Worker binding died (:worker OnBindingDied)");
    }

    void HandleWorkerDeath(string errorMessage) {
        bool shouldUnbind;
        lock (connLock) {
            UnlinkDeathRecipientLocked();
            workerMessenger = null;
            pendingConnectTcs?.TrySetException(new InvalidOperationException(errorMessage));
            pendingConnectTcs = null;
            shouldUnbind = serviceBoundRequested;
            serviceBoundRequested = false;
        }
        if (shouldUnbind) {
            SafeUnbindService();
        }
        AppLogger.Warn("WORKER", errorMessage);
        FailAllPendingJobs(WorkerJobStatus.AbortedLowMemory, "Worker process died (:worker LMKD/crash)");
    }

    void UnlinkDeathRecipientLocked() {
        if (linkedBinder != null) {
            try {
                linkedBinder.UnlinkToDeath(deathRecipient, 0);
            } catch {
                // Already unlinked or dead
            }
            linkedBinder = null;
        }
    }

    void FailAllPendingJobs(WorkerJobStatus status, string errorMessage) {
        foreach (KeyValuePair<string, PendingJobState> kv in pendingJobs) {
            if (pendingJobs.TryRemove(kv.Key, out PendingJobState? state)) {
                state.Tcs.TrySetResult(new WorkerJobResult(
                    kv.Key,
                    status,
                    state.OutputPath,
                    errorMessage,
                    state.LastPssMb));
            }
        }
    }

    void OnCallerCancelledJob(string jobId, PendingJobState state) {
        int prev = Interlocked.CompareExchange(ref state.Dispatched, 2, 0);
        if (prev != 1) {
            state.Tcs.TrySetResult(new WorkerJobResult(
                jobId,
                WorkerJobStatus.Cancelled,
                state.OutputPath,
                "Job cancelled before dispatch.",
                state.LastPssMb));
            return;
        }
        _ = Task.Run(async () => {
            try {
                lock (state.DispatchLock) {
                    // Ensure target.Send(MsgExecuteJob) has completed before sending MsgCancelJob.
                }
                await CancelJobAsync(jobId, CancellationToken.None).ConfigureAwait(false);
                await Task.Delay(CancelGraceTimeout).ConfigureAwait(false);
            } catch {
                // Best-effort cancel notification
            }
            state.Tcs.TrySetResult(new WorkerJobResult(
                jobId,
                WorkerJobStatus.Cancelled,
                state.OutputPath,
                "Job cancelled by caller.",
                state.LastPssMb));
        });
    }

    void HandleReplyMessage(Message msg) {
        switch (msg.What) {
            case WorkerIpcProtocol.MsgJobProgress: {
                try {
                    WorkerJobProgress prog = WorkerIpcProtocol.ReadJobProgress(msg);
                    if (pendingJobs.TryGetValue(prog.JobId, out PendingJobState? state)) {
                        if (prog.MeasuredPssMb.HasValue && prog.MeasuredPssMb.Value > state.LastPssMb) {
                            state.LastPssMb = prog.MeasuredPssMb.Value;
                        }
                        state.Progress?.Report(prog);
                    }
                } catch (Exception ex) {
                    AppLogger.Warn("WORKER", $"Failed to parse MsgJobProgress: {ex.Message}");
                }
                break;
            }

            case WorkerIpcProtocol.MsgJobResult: {
                try {
                    WorkerJobResult result = WorkerIpcProtocol.ReadJobResult(msg);
                    if (pendingJobs.TryRemove(result.JobId, out PendingJobState? state)) {
                        state.Tcs.TrySetResult(result);
                    }
                } catch (Exception ex) {
                    AppLogger.Warn("WORKER", $"Failed to parse MsgJobResult: {ex.Message}");
                }
                break;
            }
        }
    }

    sealed class PendingJobState : IDisposable {
        public PendingJobState(string jobId, string? outputPath, IProgress<WorkerJobProgress>? progress) {
            JobId = jobId;
            OutputPath = outputPath;
            Progress = progress;
        }

        public object DispatchLock { get; } = new();
        public int Dispatched;
        public string JobId { get; }
        public string? OutputPath { get; }
        public IProgress<WorkerJobProgress>? Progress { get; }
        public TaskCompletionSource<WorkerJobResult> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration CancelRegistration { get; set; }
        public double LastPssMb { get; set; }

        public void Dispose() {
            try {
                CancelRegistration.Dispose();
            } catch {
                // Ignore
            }
        }
    }

    sealed class WorkerServiceConnection : Java.Lang.Object, IServiceConnection {
        readonly WeakReference<WorkerJobCoordinator> ownerRef;

        public WorkerServiceConnection(WorkerJobCoordinator owner) {
            ownerRef = new WeakReference<WorkerJobCoordinator>(owner);
        }

        public void OnServiceConnected(ComponentName? name, IBinder? service) {
            if (ownerRef.TryGetTarget(out WorkerJobCoordinator? owner)) {
                owner.OnServiceConnectedInternal(service);
            }
        }

        public void OnServiceDisconnected(ComponentName? name) {
            if (ownerRef.TryGetTarget(out WorkerJobCoordinator? owner)) {
                owner.OnServiceDisconnectedInternal();
            }
        }

        public void OnBindingDied(ComponentName? name) {
            if (ownerRef.TryGetTarget(out WorkerJobCoordinator? owner)) {
                owner.OnBindingDiedInternal();
            }
        }
    }

    sealed class WorkerDeathRecipient : Java.Lang.Object, IBinderDeathRecipient {
        readonly WeakReference<WorkerJobCoordinator> ownerRef;

        public WorkerDeathRecipient(WorkerJobCoordinator owner) {
            ownerRef = new WeakReference<WorkerJobCoordinator>(owner);
        }

        public void BinderDied() {
            if (ownerRef.TryGetTarget(out WorkerJobCoordinator? owner)) {
                owner.OnBinderDiedInternal();
            }
        }
    }

    sealed class ClientReplyHandler : Handler {
        readonly WeakReference<WorkerJobCoordinator> ownerRef;

        public ClientReplyHandler(WorkerJobCoordinator owner, Looper looper) : base(looper) {
            ownerRef = new WeakReference<WorkerJobCoordinator>(owner);
        }

        public override void HandleMessage(Message msg) {
            if (ownerRef.TryGetTarget(out WorkerJobCoordinator? owner)) {
                owner.HandleReplyMessage(msg);
            }
        }
    }
}
