#nullable enable

using Android.Content;
using Android.OS;

using CavernizeAndroid.Services;

namespace CavernizeAndroid.Playback;

/// <summary>Lease categories that keep CPU awake for real-time audio playback or live mic monitoring.</summary>
[Flags]
public enum WakeLockLeaseKind {
    None = 0,
    Playback = 1,
    LiveMonitor = 2
}

/// <summary>
/// Reference-counted <see cref="PowerManager.WakeLock"/> (<see cref="WakeLockFlags.Partial"/>) controller
/// ensuring CPU wakefulness during active playback/monitoring with bounded safety timeout and leak-free release.
/// </summary>
public sealed class PartialWakeLockController : IDisposable {
    const long MaxLeaseTimeoutMs = 6L * 60L * 60L * 1000L; // 6h failsafe

    readonly PowerManager.WakeLock? wakeLock;
    readonly object sync = new();

    WakeLockLeaseKind activeLeases = WakeLockLeaseKind.None;
    bool disposed;

    /// <summary>Currently held lease mask.</summary>
    public WakeLockLeaseKind ActiveLeases {
        get {
            lock (sync) {
                return activeLeases;
            }
        }
    }

    /// <summary>True when at least one wake-lock lease is active.</summary>
    public bool IsHeld => ActiveLeases != WakeLockLeaseKind.None;

    public PartialWakeLockController(Context context) {
        if (context == null) {
            throw new ArgumentNullException(nameof(context));
        }
        Context appCtx = context.ApplicationContext ?? context;
        try {
            if (appCtx.GetSystemService(Context.PowerService) is PowerManager pm) {
                wakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "Cavernize:PlaybackWakeLock");
                if (wakeLock != null) {
                    wakeLock.SetReferenceCounted(false);
                }
            }
        } catch (Exception ex) {
            AppLogger.Warn("AUDIO", $"PartialWakeLockController init failed: {ex.Message}");
        }
    }

    /// <summary>Acquires a partial wakelock lease for <paramref name="kind"/>.</summary>
    public void Acquire(WakeLockLeaseKind kind) {
        if (kind == WakeLockLeaseKind.None) {
            return;
        }
        lock (sync) {
            if (disposed) {
                return;
            }
            activeLeases |= kind;
            if (wakeLock != null && !wakeLock.IsHeld) {
                try {
                    wakeLock.Acquire(MaxLeaseTimeoutMs);
                } catch (Exception ex) {
                    AppLogger.Warn("AUDIO", $"WakeLock.Acquire failed: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Releases a partial wakelock lease for <paramref name="kind"/>.</summary>
    public void Release(WakeLockLeaseKind kind) {
        if (kind == WakeLockLeaseKind.None) {
            return;
        }
        lock (sync) {
            activeLeases &= ~kind;
            if (activeLeases == WakeLockLeaseKind.None && wakeLock != null) {
                try {
                    if (wakeLock.IsHeld) {
                        wakeLock.Release();
                    }
                } catch {
                    // Ignore
                }
            }
        }
    }

    /// <summary>Releases all held leases immediately.</summary>
    public void ReleaseAll() {
        lock (sync) {
            activeLeases = WakeLockLeaseKind.None;
            if (wakeLock != null) {
                try {
                    if (wakeLock.IsHeld) {
                        wakeLock.Release();
                    }
                } catch {
                    // Ignore
                }
            }
        }
    }

    public void Dispose() {
        lock (sync) {
            if (disposed) {
                return;
            }
            disposed = true;
            activeLeases = WakeLockLeaseKind.None;
            if (wakeLock != null) {
                try {
                    if (wakeLock.IsHeld) {
                        wakeLock.Release();
                    }
                    wakeLock.Dispose();
                } catch {
                    // Ignore
                }
            }
        }
    }
}
