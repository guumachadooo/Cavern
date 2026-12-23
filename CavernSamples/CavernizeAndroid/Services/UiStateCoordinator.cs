using Cavernize.Logic.State;

namespace CavernizeAndroid.Services;

/// <summary>
/// Reactive state domains across Play, 3D Room, Studio/Export, and Settings.
/// </summary>
[Flags]
public enum UiStateDomain {
    None = 0,
    Playback = 1 << 0,
    Volume = 1 << 1,
    SpatialOutput = 1 << 2,
    Upmix = 1 << 3,
    Neural = 1 << 4,
    Room3D = 1 << 5,
    StudioExport = 1 << 6,
    Settings = 1 << 7,
    All = Playback | Volume | SpatialOutput | Upmix | Neural | Room3D | StudioExport | Settings
}

/// <summary>
/// Central reactive UI coordinator replacing scattered ad-hoc multi-refresh chains.
/// Coalesces domain invalidations into single-pass UI updates with a strict reentrancy loop guard.
/// </summary>
public sealed class UiStateCoordinator {
    const int MaxCascadePasses = 2;

    readonly List<(UiStateDomain Domain, int Order, Action Handler)> subscribers = [];
    readonly object stateLock = new();
    Func<Action, bool> postToUi;
    Func<bool> isOnUiThread;
    UiStateDomain pendingDomains;
    bool batchScheduled;
    bool deferredFlushRequested;
    volatile bool isUpdatingFromCoordinator;
    volatile bool inFlushPass;
    volatile bool disposed;
    volatile AppStateStore boundStateStore;
    long lastCommittedEpochValue;

    /// <summary>
    /// True while the coordinator is synchronizing view widgets, preventing UI event handlers
    /// from re-emitting state changes back into the store/engine.
    /// </summary>
    public bool IsUpdatingFromCoordinator => isUpdatingFromCoordinator;

    /// <summary>Currently bound reactive <see cref="AppStateStore"/>, or <c>null</c> when unbound.</summary>
    public AppStateStore BoundStateStore => boundStateStore;

    /// <summary>Highest <see cref="StateEpoch"/> committed through this coordinator bridge.</summary>
    public StateEpoch LastCommittedEpoch => new(Volatile.Read(ref lastCommittedEpochValue));

    /// <summary>Configures the UI-thread dispatcher used to coalesce batched refreshes.</summary>
    public void SetDispatcher(Action<Action> dispatcher) {
        postToUi = dispatcher == null ? null : action => {
            dispatcher(action);
            return true;
        };
    }

    /// <summary>Configures a UI-thread dispatcher returning whether the callback was accepted.</summary>
    public void SetDispatcher(Func<Action, bool> dispatcher, Func<bool> isOnUiThread = null) {
        postToUi = dispatcher;
        this.isOnUiThread = isOnUiThread;
    }

    /// <summary>
    /// Optionally binds a reactive <see cref="AppStateStore"/> so flushed UI domain batches
    /// advance the store <see cref="StateEpoch"/> (and spatial generation on topology updates).
    /// Passing <c>null</c> unbinds any previously bound store.
    /// </summary>
    public void BindAppStateStore(AppStateStore stateStore) {
        if (disposed || stateStore == null) {
            UnbindAppStateStore();
            return;
        }
        if (ReferenceEquals(boundStateStore, stateStore)) {
            return;
        }
        boundStateStore = stateStore;
        Volatile.Write(ref lastCommittedEpochValue, stateStore.Current.Epoch.Value);
    }

    /// <summary>Detaches any bound <see cref="AppStateStore"/> from this coordinator.</summary>
    public void UnbindAppStateStore() {
        boundStateStore = null;
        Volatile.Write(ref lastCommittedEpochValue, 0L);
    }

    /// <summary>Clears all registered domain subscribers (e.g., before rebuilding root UI on locale change).</summary>
    public void ClearSubscriptions() {
        lock (stateLock) {
            subscribers.Clear();
            pendingDomains = UiStateDomain.None;
            batchScheduled = false;
            deferredFlushRequested = false;
        }
    }

    /// <summary>Subscribes a deterministic handler to one or more <see cref="UiStateDomain"/> flags.</summary>
    public void Subscribe(UiStateDomain domain, Action handler, int order = 0) {
        if (handler == null || domain == UiStateDomain.None) {
            return;
        }
        lock (stateLock) {
            subscribers.Add((domain, order, handler));
            subscribers.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        }
    }

    /// <summary>
    /// Executes programmatic UI synchronization under <see cref="IsUpdatingFromCoordinator"/>
    /// so widget change listeners cannot trigger feedback loops.
    /// </summary>
    public void RunGuarded(Action action) {
        if (action == null) {
            return;
        }
        bool prev = isUpdatingFromCoordinator;
        bool prevInFlush = inFlushPass;
        isUpdatingFromCoordinator = true;
        inFlushPass = false;
        try {
            action();
        } finally {
            inFlushPass = prevInFlush;
            isUpdatingFromCoordinator = prev;
        }
        if (!prev) {
            SchedulePendingViaDispatcherIfNeeded();
        }
    }

    /// <summary>
    /// Marks <paramref name="domains"/> dirty and dispatches a single-pass batched refresh
    /// (coalesced via UI dispatcher unless <paramref name="immediate"/> is true).
    /// </summary>
    public void NotifyChanged(UiStateDomain domains, bool immediate = false) {
        if (disposed || domains == UiStateDomain.None) {
            return;
        }
        Func<bool> uiThreadCheck = isOnUiThread;
        bool isOffUiThread = uiThreadCheck != null && !uiThreadCheck();
        Func<Action, bool> dispatcher = postToUi;
        bool shouldPost = false;
        bool shouldFlushNow = false;
        lock (stateLock) {
            if (!isOffUiThread && isUpdatingFromCoordinator) {
                if (inFlushPass) {
                    pendingDomains |= domains;
                }
                return;
            }
            pendingDomains |= domains;
            if ((immediate && !isOffUiThread) || dispatcher == null) {
                if (isOffUiThread && dispatcher == null) {
                    return;
                }
                shouldFlushNow = true;
            } else if (!batchScheduled) {
                batchScheduled = true;
                shouldPost = true;
            }
        }
        if (shouldFlushNow) {
            FlushPending();
            return;
        }
        if (shouldPost) {
            PostFlush(dispatcher);
        }
    }

    /// <summary>Flushes all accumulated dirty domains in deterministic subscriber order.</summary>
    public void FlushPending() {
        if (disposed) {
            lock (stateLock) {
                batchScheduled = false;
            }
            return;
        }
        if (isUpdatingFromCoordinator) {
            lock (stateLock) {
                batchScheduled = false;
                if (!disposed && pendingDomains != UiStateDomain.None) {
                    deferredFlushRequested = true;
                }
            }
            return;
        }
        UiStateDomain flushedDomains = UiStateDomain.None;
        for (int pass = 0; pass < MaxCascadePasses; pass++) {
            UiStateDomain batch;
            (UiStateDomain Domain, int Order, Action Handler)[] snapshot;
            lock (stateLock) {
                batch = pendingDomains;
                pendingDomains = UiStateDomain.None;
                batchScheduled = false;
                if (batch == UiStateDomain.None) {
                    break;
                }
                snapshot = [.. subscribers];
            }
            flushedDomains |= batch;

            inFlushPass = true;
            isUpdatingFromCoordinator = true;
            try {
                for (int i = 0; i < snapshot.Length; i++) {
                    var sub = snapshot[i];
                    if ((sub.Domain & batch) != 0) {
                        sub.Handler();
                    }
                }
            } finally {
                inFlushPass = false;
                isUpdatingFromCoordinator = false;
            }
        }
        Func<Action, bool> followUpDispatcher = null;
        lock (stateLock) {
            batchScheduled = false;
            bool hasMore = pendingDomains != UiStateDomain.None || deferredFlushRequested;
            deferredFlushRequested = false;
            if (!disposed && hasMore && postToUi != null) {
                batchScheduled = true;
                followUpDispatcher = postToUi;
            }
        }
        if (followUpDispatcher != null) {
            PostFlush(followUpDispatcher);
        }
        if (flushedDomains != UiStateDomain.None) {
            AdvanceBoundStateStore(flushedDomains);
        }
    }

    void SchedulePendingViaDispatcherIfNeeded() {
        Func<Action, bool> dispatcher = postToUi;
        bool shouldPost = false;
        lock (stateLock) {
            bool needFlush = deferredFlushRequested || pendingDomains != UiStateDomain.None;
            deferredFlushRequested = false;
            if (!needFlush || disposed || pendingDomains == UiStateDomain.None || batchScheduled || dispatcher == null) {
                return;
            }
            batchScheduled = true;
            shouldPost = true;
        }
        if (shouldPost) {
            PostFlush(dispatcher);
        }
    }

    void PostFlush(Func<Action, bool> dispatcher) {
        bool posted = false;
        try {
            posted = dispatcher(FlushPending);
        } catch {
            posted = false;
        }
        if (!posted) {
            lock (stateLock) {
                batchScheduled = false;
            }
        }
    }

    void AdvanceBoundStateStore(UiStateDomain flushedDomains) {
        AppStateStore store = boundStateStore;
        if (disposed || store == null) {
            return;
        }
        bool bumpSpatialGeneration =
            (flushedDomains & (UiStateDomain.SpatialOutput | UiStateDomain.Upmix | UiStateDomain.Room3D)) != 0;
        try {
            Task<StateEpoch> task = store.DispatchAsync(prev => bumpSpatialGeneration
                ? prev with { SpatialDsp = prev.SpatialDsp with { Generation = prev.SpatialDsp.Generation + 1 } }
                : prev);
            _ = task.ContinueWith(
                t => {
                    if (t.IsCompletedSuccessfully) {
                        if (disposed || !ReferenceEquals(boundStateStore, store)) {
                            return;
                        }
                        long nextVal = t.Result.Value;
                        long observed = Volatile.Read(ref lastCommittedEpochValue);
                        while (nextVal > observed) {
                            if (disposed || !ReferenceEquals(boundStateStore, store)) {
                                break;
                            }
                            long prev = Interlocked.CompareExchange(ref lastCommittedEpochValue, nextVal, observed);
                            if (prev == observed) {
                                break;
                            }
                            observed = prev;
                        }
                    } else {
                        _ = t.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        } catch {
            // Ignore best-effort reactive bridge dispatch errors during store disposal
        }
    }

    /// <summary>Marks the coordinator disposed so late callbacks become no-ops.</summary>
    public void Dispose() {
        disposed = true;
        UnbindAppStateStore();
        ClearSubscriptions();
        postToUi = null;
    }
}
