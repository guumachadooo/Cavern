#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Cavernize.Logic.State;

/// <summary>
/// Single-reader reactive state store providing lock-free snapshot reads and serialized reducer dispatch.
/// </summary>
public sealed class AppStateStore : IAsyncDisposable {
    interface ISubscriberEntry {
        void NotifyIfChanged(AppStateSnapshot previous, AppStateSnapshot current);
    }

    sealed class SubscriberEntry<TSelected> : ISubscriberEntry {
        readonly object notifyGate = new();
        readonly Func<AppStateSnapshot, TSelected> selector;
        readonly Action<TSelected, StateEpoch> onChanged;
        readonly IEqualityComparer<TSelected> comparer;
        bool hasEmitted;
        StateEpoch lastEmittedEpoch;

        public SubscriberEntry(
            Func<AppStateSnapshot, TSelected> selector,
            Action<TSelected, StateEpoch> onChanged,
            IEqualityComparer<TSelected>? comparer) {
            this.selector = selector;
            this.onChanged = onChanged;
            this.comparer = comparer ?? EqualityComparer<TSelected>.Default;
        }

        public void EmitCurrent(AppStateSnapshot current) {
            lock (notifyGate) {
                if (hasEmitted && current.Epoch <= lastEmittedEpoch) {
                    return;
                }

                hasEmitted = true;
                lastEmittedEpoch = current.Epoch;
                onChanged(selector(current), current.Epoch);
            }
        }

        public void NotifyIfChanged(AppStateSnapshot previous, AppStateSnapshot current) {
            lock (notifyGate) {
                if (hasEmitted && current.Epoch <= lastEmittedEpoch) {
                    return;
                }

                if (StateSelector.SelectDistinct(previous, current, selector, out TSelected nextValue, comparer)) {
                    hasEmitted = true;
                    lastEmittedEpoch = current.Epoch;
                    onChanged(nextValue, current.Epoch);
                }
            }
        }
    }

    readonly record struct MutationItem(
        Func<AppStateSnapshot, AppStateSnapshot> Reducer,
        TaskCompletionSource<StateEpoch> Completion,
        CancellationToken CancellationToken);

    readonly Channel<MutationItem> mailbox;
    readonly object subscribersLock = new();
    readonly object disposeLock = new();
    readonly List<ISubscriberEntry> subscribers = new();
    readonly CancellationTokenSource disposeCts = new();
    readonly Task readerTask;

    AppStateSnapshot snapshot;
    Task? disposeTask;
    int disposed;

    /// <summary>Current committed application state snapshot read lock-free via <see cref="Volatile.Read{T}(ref T)"/>.</summary>
    public AppStateSnapshot Current => Volatile.Read(ref snapshot);

    /// <summary>Initializes the store with an optional starting snapshot and launches the single-reader mailbox loop.</summary>
    public AppStateStore(AppStateSnapshot? initialSnapshot = null) {
        snapshot = initialSnapshot ?? AppStateSnapshot.Initial;
        mailbox = Channel.CreateUnbounded<MutationItem>(new UnboundedChannelOptions {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        readerTask = ProcessMutationsAsync();
    }

    /// <summary>
    /// Enqueues a reducer to execute serially on the store mailbox, returning the committed <see cref="StateEpoch"/>.
    /// </summary>
    public Task<StateEpoch> DispatchAsync(
        Func<AppStateSnapshot, AppStateSnapshot> reducer,
        CancellationToken cancellationToken = default) {
        if (reducer is null) {
            throw new ArgumentNullException(nameof(reducer));
        }

        if (cancellationToken.IsCancellationRequested) {
            return Task.FromCanceled<StateEpoch>(cancellationToken);
        }

        if (Volatile.Read(ref disposed) != 0) {
            return Task.FromException<StateEpoch>(new ObjectDisposedException(nameof(AppStateStore)));
        }

        TaskCompletionSource<StateEpoch> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MutationItem item = new(reducer, completion, cancellationToken);
        if (!mailbox.Writer.TryWrite(item)) {
            return Task.FromException<StateEpoch>(new ObjectDisposedException(nameof(AppStateStore)));
        }

        return completion.Task;
    }

    /// <summary>
    /// Subscribes to distinct changes of a projected state slice.
    /// </summary>
    public IDisposable Subscribe<TSelected>(
        Func<AppStateSnapshot, TSelected> selector,
        Action<TSelected, StateEpoch> onChanged,
        bool emitCurrent = false,
        IEqualityComparer<TSelected>? comparer = null) {
        if (selector is null) {
            throw new ArgumentNullException(nameof(selector));
        }

        if (onChanged is null) {
            throw new ArgumentNullException(nameof(onChanged));
        }

        if (Volatile.Read(ref disposed) != 0) {
            throw new ObjectDisposedException(nameof(AppStateStore));
        }

        SubscriberEntry<TSelected> entry = new(selector, onChanged, comparer);
        AppStateSnapshot currentSnapshot;
        lock (subscribersLock) {
            if (Volatile.Read(ref disposed) != 0) {
                throw new ObjectDisposedException(nameof(AppStateStore));
            }

            subscribers.Add(entry);
            currentSnapshot = Volatile.Read(ref snapshot);
        }

        if (emitCurrent) {
            try {
                entry.EmitCurrent(currentSnapshot);
            } catch {
                RemoveSubscriber(entry);
                throw;
            }
        }

        return new StateSubscription(() => RemoveSubscriber(entry));
    }

    /// <summary>
    /// Streams the current projected value followed by subsequent distinct changes as an async sequence.
    /// </summary>
    public async IAsyncEnumerable<(TSelected Value, StateEpoch Epoch)> ObserveAsync<TSelected>(
        Func<AppStateSnapshot, TSelected> selector,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) {
        if (selector is null) {
            throw new ArgumentNullException(nameof(selector));
        }

        Channel<(TSelected Value, StateEpoch Epoch)> outputChannel =
            Channel.CreateUnbounded<(TSelected Value, StateEpoch Epoch)>(new UnboundedChannelOptions {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        using CancellationTokenRegistration disposeRegistration = disposeCts.Token.Register(
            static state => ((ChannelWriter<(TSelected Value, StateEpoch Epoch)>)state!).TryComplete(),
            outputChannel.Writer);

        using IDisposable subscription = Subscribe(
            selector,
            (value, epoch) => outputChannel.Writer.TryWrite((value, epoch)),
            emitCurrent: true);

        await foreach ((TSelected Value, StateEpoch Epoch) item in outputChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) {
            yield return item;
        }
    }

    /// <summary>Completes the mutation mailbox and awaits termination of the reader loop.</summary>
    public ValueTask DisposeAsync() {
        lock (disposeLock) {
            disposeTask ??= DisposeCoreAsync();
            return new ValueTask(disposeTask);
        }
    }

    async Task DisposeCoreAsync() {
        Volatile.Write(ref disposed, 1);
        mailbox.Writer.TryComplete();

        await readerTask.ConfigureAwait(false);

        disposeCts.Cancel();
        disposeCts.Dispose();

        lock (subscribersLock) {
            subscribers.Clear();
        }
    }

    async Task ProcessMutationsAsync() {
        try {
            await foreach (MutationItem item in mailbox.Reader.ReadAllAsync().ConfigureAwait(false)) {
                if (item.CancellationToken.IsCancellationRequested) {
                    item.Completion.TrySetCanceled(item.CancellationToken);
                    continue;
                }

                try {
                    AppStateSnapshot previous = Volatile.Read(ref snapshot);
                    AppStateSnapshot proposed = item.Reducer(previous);
                    if (proposed is null) {
                        throw new InvalidOperationException("State reducer returned a null snapshot.");
                    }

                    StateEpoch nextEpoch = previous.Epoch.Next();
                    AppStateSnapshot nextSnapshot = proposed with { Epoch = nextEpoch };
                    Volatile.Write(ref snapshot, nextSnapshot);
                    NotifySubscribers(previous, nextSnapshot);
                    item.Completion.TrySetResult(nextEpoch);
                } catch (Exception ex) {
                    item.Completion.TrySetException(ex);
                }
            }
        } finally {
            while (mailbox.Reader.TryRead(out MutationItem remaining)) {
                remaining.Completion.TrySetException(new ObjectDisposedException(nameof(AppStateStore)));
            }
        }
    }

    void NotifySubscribers(AppStateSnapshot previous, AppStateSnapshot current) {
        ISubscriberEntry[] snapshotListeners;
        lock (subscribersLock) {
            if (subscribers.Count == 0) {
                return;
            }

            snapshotListeners = subscribers.ToArray();
        }

        for (int i = 0; i < snapshotListeners.Length; i++) {
            try {
                snapshotListeners[i].NotifyIfChanged(previous, current);
            } catch {
                // Keep the state mailbox healthy even if an observer callback throws.
            }
        }
    }

    void RemoveSubscriber(ISubscriberEntry entry) {
        lock (subscribersLock) {
            subscribers.Remove(entry);
        }
    }
}
