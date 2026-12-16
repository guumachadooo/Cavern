#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;

namespace CavernizeAndroid.Settings;

/// <summary>
/// Immutable notification payload emitted whenever one or more persisted settings keys change.
/// </summary>
public sealed record SettingsChangedEvent(IReadOnlyList<string> ChangedKeys, long Epoch);

/// <summary>
/// Thread-safe in-process pub/sub bus for settings mutations with monotonic epoch tracking.
/// </summary>
public sealed class SettingsChangedBus {
    readonly object listenersLock = new();
    readonly object publishGate = new();
    readonly List<Subscription> listeners = [];
    readonly Queue<SettingsChangedEvent> pendingEvents = new();
    bool isDispatching;
    long epoch;

    /// <summary>Latest published mutation epoch.</summary>
    public long CurrentEpoch => Interlocked.Read(ref epoch);

    /// <summary>Subscribes <paramref name="listener"/> to all settings change events.</summary>
    public IDisposable Subscribe(Action<SettingsChangedEvent> listener) {
        ArgumentNullException.ThrowIfNull(listener);
        Subscription sub = new(this, listener);
        lock (listenersLock) {
            listeners.Add(sub);
        }
        return sub;
    }

    /// <summary>Subscribes <paramref name="listener"/> to events matching any key in <paramref name="keys"/> (case-insensitive).</summary>
    public IDisposable SubscribeKeys(IEnumerable<string> keys, Action<SettingsChangedEvent> listener) {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(listener);
        HashSet<string> keySet = new(StringComparer.OrdinalIgnoreCase);
        foreach (string key in keys) {
            if (!string.IsNullOrWhiteSpace(key)) {
                keySet.Add(key);
            }
        }
        if (keySet.Count == 0) {
            return NoOpDisposable.Instance;
        }
        return Subscribe(ev => {
            IReadOnlyList<string> changed = ev.ChangedKeys;
            for (int i = 0; i < changed.Count; i++) {
                if (keySet.Contains(changed[i])) {
                    listener(ev);
                    return;
                }
            }
        });
    }

    /// <summary>Publishes <paramref name="changedKeys"/> to a thread-ordered snapshot of active non-disposed listeners.</summary>
    public void Publish(IReadOnlyList<string> changedKeys) {
        if (changedKeys == null || changedKeys.Count == 0) {
            return;
        }
        string[] snapshotKeys = new string[changedKeys.Count];
        for (int i = 0; i < changedKeys.Count; i++) {
            snapshotKeys[i] = changedKeys[i];
        }
        lock (publishGate) {
            long currentEpoch = Interlocked.Increment(ref epoch);
            pendingEvents.Enqueue(new SettingsChangedEvent(snapshotKeys, currentEpoch));
            if (isDispatching) {
                return;
            }
            isDispatching = true;
        }
        bool completed = false;
        try {
            while (true) {
                SettingsChangedEvent ev;
                lock (publishGate) {
                    if (pendingEvents.Count == 0) {
                        isDispatching = false;
                        completed = true;
                        break;
                    }
                    ev = pendingEvents.Dequeue();
                }
                Subscription[] snapshot;
                lock (listenersLock) {
                    if (listeners.Count == 0) {
                        continue;
                    }
                    snapshot = listeners.ToArray();
                }
                for (int i = 0; i < snapshot.Length; i++) {
                    Subscription sub = snapshot[i];
                    if (Volatile.Read(ref sub.disposed) != 0) {
                        continue;
                    }
                    try {
                        sub.Listener(ev);
                    } catch {
                        // Isolate listener failures so one subscriber cannot break others.
                    }
                }
            }
        } finally {
            if (!completed) {
                lock (publishGate) {
                    isDispatching = false;
                }
            }
        }
    }

    void Unsubscribe(Subscription sub) {
        lock (listenersLock) {
            listeners.Remove(sub);
        }
    }

    sealed class Subscription : IDisposable {
        readonly SettingsChangedBus owner;
        internal int disposed;

        public Action<SettingsChangedEvent> Listener { get; }

        public Subscription(SettingsChangedBus owner, Action<SettingsChangedEvent> listener) {
            this.owner = owner;
            Listener = listener;
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) == 0) {
                owner.Unsubscribe(this);
            }
        }
    }

    sealed class NoOpDisposable : IDisposable {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}
