namespace CavernizeAndroid.Ui;

/// <summary>
/// Holds typed UI domain controllers and an extensible typed slot registry
/// bound to the active <see cref="MainUiContext"/> lifecycle.
/// </summary>
public sealed class MainUiControllers : IDisposable {
    readonly object slotsLock = new();
    readonly Dictionary<Type, object> domainSlots = [];
    volatile bool disposed;

    /// <summary>Floating diagnostic flight-recorder pill controller.</summary>
    public FloatingRecorderController FloatingRecorder { get; set; }

    /// <summary>Registers or replaces a typed domain controller in the extensible slot table.</summary>
    public void Set<TController>(TController controller) where TController : class {
        object previous = null;
        bool isDisposedNow;
        lock (slotsLock) {
            isDisposedNow = disposed;
            if (!isDisposedNow) {
                Type key = typeof(TController);
                domainSlots.TryGetValue(key, out previous);
                if (controller == null) {
                    domainSlots.Remove(key);
                } else {
                    domainSlots[key] = controller;
                }
            }
        }
        if (isDisposedNow) {
            if (controller is IDisposable lateDisposable) {
                DisposeSafe(lateDisposable);
            }
            return;
        }
        if (previous != null && !ReferenceEquals(previous, controller) && previous is IDisposable prevDisposable) {
            DisposeSafe(prevDisposable);
        }
    }

    /// <summary>Returns a registered domain controller or <c>null</c> if absent.</summary>
    public TController Get<TController>() where TController : class {
        lock (slotsLock) {
            return domainSlots.TryGetValue(typeof(TController), out object value) ? value as TController : null;
        }
    }

    /// <summary>Returns an existing domain controller or creates, registers, and returns a new instance.</summary>
    public TController GetOrCreate<TController>(Func<TController> factory) where TController : class {
        if (factory == null) {
            throw new ArgumentNullException(nameof(factory));
        }
        lock (slotsLock) {
            if (disposed) {
                return null;
            }
            if (domainSlots.TryGetValue(typeof(TController), out object existing) && existing is TController typed) {
                return typed;
            }
        }
        TController created = factory();
        if (created == null) {
            return null;
        }
        IDisposable toDispose = null;
        TController result = null;
        lock (slotsLock) {
            if (disposed) {
                toDispose = created as IDisposable;
            } else {
                Type key = typeof(TController);
                if (domainSlots.TryGetValue(key, out object raced) && raced is TController racedTyped) {
                    if (!ReferenceEquals(raced, created)) {
                        toDispose = created as IDisposable;
                    }
                    result = racedTyped;
                } else {
                    domainSlots[key] = created;
                    result = created;
                }
            }
        }
        DisposeSafe(toDispose);
        return result;
    }

    /// <summary>Attempts to retrieve a registered domain controller of type <typeparamref name="TController"/>.</summary>
    public bool TryGet<TController>(out TController controller) where TController : class {
        lock (slotsLock) {
            if (domainSlots.TryGetValue(typeof(TController), out object value) && value is TController typed) {
                controller = typed;
                return true;
            }
        }
        controller = null;
        return false;
    }

    /// <summary>Removes and optionally disposes a typed domain controller slot.</summary>
    public bool Clear<TController>(bool disposeIfDisposable = true) where TController : class {
        object removed;
        lock (slotsLock) {
            Type key = typeof(TController);
            if (!domainSlots.TryGetValue(key, out removed)) {
                return false;
            }
            domainSlots.Remove(key);
        }
        if (disposeIfDisposable && removed is IDisposable disposable) {
            DisposeSafe(disposable);
        }
        return true;
    }

    /// <summary>Disposes <see cref="FloatingRecorder"/> and all registered disposable domain controllers.</summary>
    public void DisposeAll() {
        FloatingRecorderController recorder;
        object[] snapshot;
        lock (slotsLock) {
            recorder = FloatingRecorder;
            FloatingRecorder = null;
            snapshot = [.. domainSlots.Values];
            domainSlots.Clear();
        }
        DisposeSafe(recorder);
        for (int i = 0; i < snapshot.Length; i++) {
            if (snapshot[i] is IDisposable disposable && !ReferenceEquals(disposable, recorder)) {
                DisposeSafe(disposable);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() {
        lock (slotsLock) {
            if (disposed) {
                return;
            }
            disposed = true;
        }
        DisposeAll();
    }

    static void DisposeSafe(IDisposable disposable) {
        if (disposable == null) {
            return;
        }
        try {
            disposable.Dispose();
        } catch {
            // Ignore teardown disposal errors from detached UI controllers
        }
    }
}
