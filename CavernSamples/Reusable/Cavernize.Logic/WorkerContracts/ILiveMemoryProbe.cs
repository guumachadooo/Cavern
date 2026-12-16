#nullable enable

namespace Cavernize.Logic.WorkerContracts;

/// <summary>Memory admission checkpoints guarded prior to heavy worker allocations.</summary>
public enum WorkerMemoryGate {
    /// <summary>Before creating an inference or decoder session.</summary>
    PreCreateSession,
    /// <summary>Immediately after initializing hardware execution providers.</summary>
    PostExecutionProviderInit,
    /// <summary>Before escalating from accelerator execution to CPU fallback.</summary>
    PreCpuFallbackEscalation
}

/// <summary>Instantaneous process and system memory telemetry reading.</summary>
public sealed record MemoryProbeReading(double ProcessPssMb, double AvailableSystemRamMb, string Source);

/// <summary>Result of evaluating a <see cref="WorkerMemoryGate"/> against configured memory budgets.</summary>
public sealed record MemoryGateDecision(bool Allowed, double EffectiveCapMb, double ProjectedPssMb, string Reason);

/// <summary>Abstraction for capturing live process PSS and available system RAM.</summary>
public interface ILiveMemoryProbe {
    /// <summary>Captures a live memory reading from the host runtime or OS.</summary>
    MemoryProbeReading CaptureReading();
}

/// <summary>
/// Enforces hard and governor-configured PSS ceilings across worker execution gates.
/// </summary>
public sealed class WorkerMemoryBudgetGuard {
    /// <summary>Absolute hard ceiling (in MiB) never exceeded regardless of governor configuration.</summary>
    public const double HardCeilingMb = 2600.0;

    readonly ILiveMemoryProbe probe;
    readonly double effectiveCapMb;

    /// <summary>Effective PSS cap (in MiB) bounded by <see cref="HardCeilingMb"/>.</summary>
    public double EffectiveCapMb => effectiveCapMb;

    /// <summary>Initializes the budget guard with a live probe and optional governor cap.</summary>
    public WorkerMemoryBudgetGuard(ILiveMemoryProbe probe, double governorCapMb = HardCeilingMb) {
        this.probe = probe ?? throw new ArgumentNullException(nameof(probe));
        effectiveCapMb = Math.Min(governorCapMb > 0 ? governorCapMb : HardCeilingMb, HardCeilingMb);
    }

    /// <summary>Evaluates whether <paramref name="gate"/> can proceed given <paramref name="estimatedAdditionalMb"/>.</summary>
    public MemoryGateDecision EvaluateGate(WorkerMemoryGate gate, double estimatedAdditionalMb = 0) {
        MemoryProbeReading? reading = probe.CaptureReading();
        if (reading is null) {
            return new MemoryGateDecision(
                false,
                effectiveCapMb,
                double.NaN,
                $"Gate {gate} denied: live memory probe returned null reading.");
        }

        if (double.IsNaN(reading.ProcessPssMb) || double.IsInfinity(reading.ProcessPssMb) || reading.ProcessPssMb < 0d) {
            return new MemoryGateDecision(
                false,
                effectiveCapMb,
                double.NaN,
                $"Gate {gate} denied: invalid ProcessPssMb ({reading.ProcessPssMb}) from {reading.Source}.");
        }

        if (double.IsNaN(estimatedAdditionalMb) || double.IsInfinity(estimatedAdditionalMb) || estimatedAdditionalMb < 0d) {
            return new MemoryGateDecision(
                false,
                effectiveCapMb,
                double.NaN,
                $"Gate {gate} denied: invalid estimatedAdditionalMb ({estimatedAdditionalMb}).");
        }

        double projectedPssMb = reading.ProcessPssMb + estimatedAdditionalMb;
        bool allowed = !double.IsNaN(projectedPssMb) && !double.IsInfinity(projectedPssMb) && projectedPssMb <= effectiveCapMb;
        string verdict = allowed ? "allowed" : "denied";
        string reason =
            $"Gate {gate} {verdict}: projected {projectedPssMb:F1} MiB " +
            $"(pss={reading.ProcessPssMb:F1} + delta={estimatedAdditionalMb:F1}, avail={reading.AvailableSystemRamMb:F1}, src={reading.Source}) " +
            $"vs cap {effectiveCapMb:F1} MiB.";

        return new MemoryGateDecision(allowed, effectiveCapMb, projectedPssMb, reason);
    }
}
