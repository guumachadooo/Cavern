#nullable enable

namespace CavernizeAndroid.Playback;

/// <summary>
/// Serializes off-UI track-open and decode pipelines using a <see cref="SemaphoreSlim"/> gate,
/// monotonic generation counter, and cooperative cancellation of superseded loads.
/// </summary>
public sealed class TrackLoadPipeline : IDisposable {
    readonly SemaphoreSlim gate = new(1, 1);
    readonly object ctsLock = new();

    CancellationTokenSource? activeCts;
    long generation;
    int activeWaiters;
    bool disposed;
    int gateDisposed;

    /// <summary>Latest monotonically incremented track-load generation.</summary>
    public long CurrentGeneration => Interlocked.Read(ref generation);

    /// <summary>Cancels any currently in-flight track-load operation without blocking the caller.</summary>
    public long CancelActiveLoad() {
        long nextGen;
        CancellationTokenSource? prev;
        lock (ctsLock) {
            nextGen = Interlocked.Increment(ref generation);
            prev = activeCts;
            activeCts = null;
        }
        try {
            prev?.Cancel();
        } catch {
            // Ignore
        }
        return nextGen;
    }

    /// <summary>
    /// Cancels any previous track load, acquires the pipeline gate off-UI, and executes <paramref name="work"/>
    /// if not superseded by a newer load generation.
    /// </summary>
    public async Task<T> ExecuteExclusiveAsync<T>(
        Func<CancellationToken, long, Task<T>> work,
        CancellationToken callerToken = default) {
        if (work == null) {
            throw new ArgumentNullException(nameof(work));
        }
        if (disposed) {
            throw new ObjectDisposedException(nameof(TrackLoadPipeline));
        }

        CancellationTokenSource myCts = callerToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
            : new CancellationTokenSource();

        long myGen;
        CancellationTokenSource? prev;
        lock (ctsLock) {
            if (disposed) {
                myCts.Dispose();
                throw new ObjectDisposedException(nameof(TrackLoadPipeline));
            }
            myGen = Interlocked.Increment(ref generation);
            prev = activeCts;
            activeCts = myCts;
            Interlocked.Increment(ref activeWaiters);
        }
        try {
            prev?.Cancel();
        } catch {
            // Ignore
        }

        bool acquired = false;
        try {
            await gate.WaitAsync(myCts.Token).ConfigureAwait(false);
            acquired = true;
            myCts.Token.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref generation) != myGen) {
                throw new OperationCanceledException("Track load superseded by a newer request.");
            }
            return await work(myCts.Token, myGen).ConfigureAwait(false);
        } finally {
            if (acquired) {
                try {
                    gate.Release();
                } catch {
                    // Ignore if concurrently shutting down
                }
            }
            bool shouldDisposeGate = false;
            lock (ctsLock) {
                if (ReferenceEquals(activeCts, myCts)) {
                    activeCts = null;
                }
                int remaining = Interlocked.Decrement(ref activeWaiters);
                if (disposed && remaining == 0 && Interlocked.Exchange(ref gateDisposed, 1) == 0) {
                    shouldDisposeGate = true;
                }
            }
            try {
                myCts.Dispose();
            } catch {
                // Ignore
            }
            if (shouldDisposeGate) {
                try {
                    gate.Dispose();
                } catch {
                    // Ignore
                }
            }
        }
    }

    public void Dispose() {
        CancellationTokenSource? prev;
        bool shouldDisposeGate = false;
        lock (ctsLock) {
            if (disposed) {
                return;
            }
            disposed = true;
            prev = activeCts;
            activeCts = null;
            if (Volatile.Read(ref activeWaiters) == 0 && Interlocked.Exchange(ref gateDisposed, 1) == 0) {
                shouldDisposeGate = true;
            }
        }
        try {
            prev?.Cancel();
        } catch {
            // Ignore
        }
        if (shouldDisposeGate) {
            try {
                gate.Dispose();
            } catch {
                // Ignore
            }
        }
    }
}
