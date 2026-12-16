#nullable enable

namespace Cavernize.Logic.WorkerContracts;

/// <summary>Supported out-of-process worker job categories.</summary>
public enum WorkerJobKind {
    /// <summary>Neural inference / stem or spatial restoration session.</summary>
    NeuralInference,
    /// <summary>FFmpeg transcoding or container remuxing.</summary>
    FfmpegTranscode,
    /// <summary>Dolby TrueHD / Atmos decoding via native decoder.</summary>
    TrueHdDecode,
    /// <summary>Offline Cavernize studio batch export.</summary>
    StudioBatchExport,
    /// <summary>Multi-stem audio extraction job.</summary>
    StemExtraction,
    /// <summary>Deep offline FFT / spectrum diagnostic pass.</summary>
    DeepFftAnalysis
}

/// <summary>Lifecycle states reported by the <c>:worker</c> execution host.</summary>
public enum WorkerJobStatus {
    /// <summary>Job is accepted and waiting in the worker queue.</summary>
    Queued,
    /// <summary>Job is actively executing on the worker process.</summary>
    Running,
    /// <summary>Job completed successfully.</summary>
    Completed,
    /// <summary>Job terminated with an execution error.</summary>
    Failed,
    /// <summary>Job was cancelled before completion.</summary>
    Cancelled,
    /// <summary>Job was aborted preemptively due to memory ceiling enforcement.</summary>
    AbortedLowMemory
}

/// <summary>IPC request payload dispatched from the UI/audio host to the isolated <c>:worker</c> process.</summary>
public sealed record WorkerJobRequest(
    string JobId,
    WorkerJobKind Kind,
    string InputPath,
    string? OutputPath,
    IReadOnlyDictionary<string, string>? Parameters = null,
    long? MaxMemoryMb = null) {
    /// <summary>Maximum serialized control message size in bytes (64 KiB) to stay safely under Binder limits.</summary>
    public const int MaxControlMessageBytes = 65536;

    /// <summary>
    /// Validates that a serialized control payload size is strictly below <see cref="MaxControlMessageBytes"/>.
    /// </summary>
    public static void ValidateControlPayloadSize(int serializedBytes) {
        if (serializedBytes < 0) {
            throw new ArgumentOutOfRangeException(nameof(serializedBytes), serializedBytes, "Serialized byte count cannot be negative.");
        }

        if (serializedBytes >= MaxControlMessageBytes) {
            throw new InvalidOperationException(
                $"Worker control payload size ({serializedBytes} bytes) meets or exceeds limit of {MaxControlMessageBytes} bytes.");
        }
    }
}

/// <summary>Incremental progress update emitted by the <c>:worker</c> process.</summary>
public sealed record WorkerJobProgress(
    string JobId,
    WorkerJobStatus Status,
    double Progress,
    string? Message = null,
    double? MeasuredPssMb = null);

/// <summary>Terminal completion outcome returned by the <c>:worker</c> process.</summary>
public sealed record WorkerJobResult(
    string JobId,
    WorkerJobStatus Status,
    string? OutputPath,
    string? ErrorMessage = null,
    double PeakPssMb = 0);
