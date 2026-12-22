#nullable enable

using System.Globalization;

using Android.App;
using Android.Content;

using Cavernize.Logic.WorkerContracts;

namespace CavernizeAndroid.Worker;

/// <summary>
/// Live memory telemetry probe for the isolated <c>:worker</c> process.
/// Reads kernel <c>/proc/self/smaps_rollup</c> (<c>Pss:</c> + <c>Pss_Shmem:</c>) with
/// <c>/proc/self/statm</c> and <see cref="Android.OS.Debug.MemoryInfo.TotalPss"/> fallbacks,
/// and pairs process PSS with <see cref="ActivityManager.GetMemoryInfo"/> available RAM.
/// </summary>
public sealed class AndroidWorkerMemoryProbe : ILiveMemoryProbe {
    const double BytesPerMiB = 1024.0 * 1024.0;
    const double KiBPerMiB = 1024.0;

    readonly Context appContext;

    /// <summary>Initializes a live memory probe bound to the application <see cref="Context"/>.</summary>
    public AndroidWorkerMemoryProbe(Context context) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        appContext = context.ApplicationContext ?? context;
    }

    /// <inheritdoc/>
    public MemoryProbeReading CaptureReading() {
        (double processPssMb, string source) = ReadProcessPssMb();
        double availableRamMb = ReadAvailableSystemRamMb();
        return new MemoryProbeReading(processPssMb, availableRamMb, source);
    }

    /// <summary>
    /// Evaluates a <see cref="WorkerMemoryGate"/> against <see cref="WorkerMemoryBudgetGuard"/>
    /// clamped by <see cref="WorkerMemoryBudgetGuard.HardCeilingMb"/> (2600 MiB).
    /// </summary>
    public static MemoryGateDecision EvaluateGate(
        Context context,
        WorkerMemoryGate gate,
        double estimatedAdditionalMb = 0,
        double governorCapMb = WorkerMemoryBudgetGuard.HardCeilingMb) {
        Context effectiveContext = context ?? Android.App.Application.Context
            ?? throw new ArgumentNullException(nameof(context));
        AndroidWorkerMemoryProbe probe = new(effectiveContext);
        WorkerMemoryBudgetGuard guard = new(probe, governorCapMb);
        return guard.EvaluateGate(gate, estimatedAdditionalMb);
    }

    static (double PssMb, string Source) ReadProcessPssMb() {
        if (TryReadSmapsRollupMb(out double rollupMb, out double shmemMb)) {
            string src = shmemMb > 0.0
                ? $"/proc/self/smaps_rollup(shmem={shmemMb:F1}MiB)"
                : "/proc/self/smaps_rollup";
            return (rollupMb, src);
        }

        if (TryReadStatmResidentMb(out double statmMb)) {
            return (statmMb, "/proc/self/statm");
        }

        try {
            using Android.OS.Debug.MemoryInfo dmi = new();
            Android.OS.Debug.GetMemoryInfo(dmi);
            int totalPssKib = dmi.TotalPss;
            if (totalPssKib >= 0) {
                return (totalPssKib / KiBPerMiB, "Android.OS.Debug.MemoryInfo");
            }
        } catch {
            // Fall through to unavailable reading
        }

        return (double.NaN, "Unavailable");
    }

    static bool TryReadSmapsRollupMb(out double totalPssMb, out double shmemPssMb) {
        totalPssMb = 0.0;
        shmemPssMb = 0.0;
        try {
            if (!File.Exists("/proc/self/smaps_rollup")) {
                return false;
            }
            long pssKib = -1L;
            long pssShmemKib = 0L;
            foreach (string line in File.ReadLines("/proc/self/smaps_rollup")) {
                if (line.StartsWith("Pss:", StringComparison.Ordinal)) {
                    pssKib = ParseProcKiB(line);
                } else if (line.StartsWith("Pss_Shmem:", StringComparison.Ordinal)) {
                    long parsedShmem = ParseProcKiB(line);
                    if (parsedShmem >= 0L) {
                        pssShmemKib = parsedShmem;
                    }
                }
            }
            if (pssKib < 0L) {
                return false;
            }
            // Kernel smaps_rollup Pss: already includes shared-memory PSS.
            totalPssMb = pssKib / KiBPerMiB;
            shmemPssMb = pssShmemKib / KiBPerMiB;
            return true;
        } catch {
            return false;
        }
    }

    static bool TryReadStatmResidentMb(out double residentMb) {
        residentMb = 0.0;
        try {
            if (!File.Exists("/proc/self/statm")) {
                return false;
            }
            string raw = File.ReadAllText("/proc/self/statm").Trim();
            if (string.IsNullOrEmpty(raw)) {
                return false;
            }
            string[] parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) {
                return false;
            }
            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long residentPages) ||
                residentPages < 0L) {
                return false;
            }
            long pageSize = Math.Max(4096L, Environment.SystemPageSize);
            residentMb = (residentPages * (double)pageSize) / BytesPerMiB;
            return true;
        } catch {
            return false;
        }
    }

    double ReadAvailableSystemRamMb() {
        try {
            if (appContext.GetSystemService(Context.ActivityService) is ActivityManager am) {
                using ActivityManager.MemoryInfo mi = new();
                am.GetMemoryInfo(mi);
                if (mi.AvailMem > 0L) {
                    return mi.AvailMem / BytesPerMiB;
                }
            }
        } catch {
            // Fall back to /proc/meminfo if ActivityManager is unavailable
        }

        try {
            if (File.Exists("/proc/meminfo")) {
                long memAvailKib = -1L;
                long memFreeKib = 0L;
                long buffersKib = 0L;
                long cachedKib = 0L;
                foreach (string line in File.ReadLines("/proc/meminfo")) {
                    if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) {
                        memAvailKib = ParseProcKiB(line);
                    } else if (line.StartsWith("MemFree:", StringComparison.Ordinal)) {
                        memFreeKib = Math.Max(0L, ParseProcKiB(line));
                    } else if (line.StartsWith("Buffers:", StringComparison.Ordinal)) {
                        buffersKib = Math.Max(0L, ParseProcKiB(line));
                    } else if (line.StartsWith("Cached:", StringComparison.Ordinal)) {
                        cachedKib = Math.Max(0L, ParseProcKiB(line));
                    }
                }
                long effectiveKib = memAvailKib >= 0L ? memAvailKib : (memFreeKib + buffersKib + cachedKib);
                if (effectiveKib > 0L) {
                    return effectiveKib / KiBPerMiB;
                }
            }
        } catch {
            // Ignore
        }

        return 0.0;
    }

    static long ParseProcKiB(string line) {
        if (string.IsNullOrEmpty(line)) {
            return -1L;
        }
        int colon = line.IndexOf(':');
        if (colon < 0) {
            return -1L;
        }
        int i = colon + 1;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) {
            i++;
        }
        int start = i;
        while (i < line.Length && char.IsDigit(line[i])) {
            i++;
        }
        if (i <= start) {
            return -1L;
        }
        return long.TryParse(line.AsSpan(start, i - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out long kib)
            ? kib
            : -1L;
    }
}
