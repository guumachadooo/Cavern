#nullable enable

namespace Cavernize.Logic.WorkerContracts;

/// <summary>
/// Host boundary for dispatching and cancelling isolated <c>:worker</c> process jobs.
/// </summary>
public interface IWorkerExecutionHost {
    /// <summary>Gets whether the out-of-process worker channel is currently connected.</summary>
    bool IsWorkerConnected { get; }

    /// <summary>Executes a worker job asynchronously and streams optional progress updates.</summary>
    Task<WorkerJobResult> ExecuteJobAsync(
        WorkerJobRequest request,
        IProgress<WorkerJobProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Requests cooperative cancellation of an active or queued worker job.</summary>
    Task CancelJobAsync(string jobId, CancellationToken cancellationToken = default);
}
