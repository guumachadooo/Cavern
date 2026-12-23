using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;

using CavernizeAndroid.Language;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>
/// Coordinates activity-scoped modal dialogs and lifecycle-safe UI thread marshaling so teardown
/// never leaks detached windows or throws <see cref="WindowManagerBadTokenException"/>.
/// </summary>
public sealed class UiModalRunner : IDisposable {
    readonly Activity activity;
    readonly Handler uiHandler;
    readonly CancellationToken teardownToken;
    readonly object dialogLock = new();
    readonly List<WeakReference<Dialog>> activeDialogs = [];
    volatile bool disposed;

    /// <summary>
    /// Initializes a new <see cref="UiModalRunner"/> bound to an <see cref="Activity"/> lifecycle.
    /// </summary>
    public UiModalRunner(Activity activity, Handler uiHandler = null, CancellationToken teardownToken = default) {
        this.activity = activity;
        this.uiHandler = uiHandler ?? (Looper.MainLooper != null ? new Handler(Looper.MainLooper) : null);
        this.teardownToken = teardownToken;
    }

    /// <summary>
    /// Gets whether the host activity is alive and safe for presenting modal windows.
    /// </summary>
    public bool CanShowModals => !disposed && activity != null && !activity.IsFinishing && !activity.IsDestroyed;

    /// <summary>
    /// Tracks a live <see cref="Dialog"/> so it is auto-untracked on dismissal and closed on teardown.
    /// </summary>
    public void TrackDialog(Dialog dialog) {
        if (dialog == null) {
            return;
        }
        if (disposed || teardownToken.IsCancellationRequested) {
            DismissDialogSafe(dialog);
            return;
        }
        bool added = false;
        lock (dialogLock) {
            for (int i = activeDialogs.Count - 1; i >= 0; i--) {
                if (!activeDialogs[i].TryGetTarget(out Dialog existing) || existing == null) {
                    activeDialogs.RemoveAt(i);
                } else if (ReferenceEquals(existing, dialog)) {
                    return;
                }
            }
            activeDialogs.Add(new WeakReference<Dialog>(dialog));
            added = true;
        }
        if (added) {
            AttachAutoUntrack(dialog);
        }
    }

    /// <summary>
    /// Removes a <see cref="Dialog"/> from active tracking and prunes collected references.
    /// </summary>
    public void UntrackDialog(Dialog dialog) {
        lock (dialogLock) {
            for (int i = activeDialogs.Count - 1; i >= 0; i--) {
                if (!activeDialogs[i].TryGetTarget(out Dialog existing) || existing == null || (dialog != null && ReferenceEquals(existing, dialog))) {
                    activeDialogs.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Guards, displays, and tracks a modal dialog produced by <paramref name="createAndShow"/>.
    /// </summary>
    public Dialog ShowModal(Func<Dialog> createAndShow) {
        if (createAndShow == null || !CanShowModals || teardownToken.IsCancellationRequested) {
            return null;
        }
        try {
            Dialog dialog = createAndShow();
            if (dialog != null) {
                TrackDialog(dialog);
            }
            return dialog;
        } catch (WindowManagerBadTokenException) {
            return null;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// Shows a One UI 9 styled modal message dialog guarded by <see cref="CanShowModals"/>.
    /// </summary>
    public Dialog ShowMessage(
        string title,
        string message,
        OneUiIconType? icon = null,
        Color? iconBadgeColor = null,
        string positiveText = null,
        Action onPositive = null,
        string negativeText = null,
        Action onNegative = null) {
        if (!CanShowModals || teardownToken.IsCancellationRequested) {
            return null;
        }
        string resolvedPositive = positiveText ?? AndroidStrings.Active["OkBtn"];
        return ShowModal(() => OneUiModalDialog.Show(
            activity,
            title,
            message,
            icon: icon ?? OneUiIconType.Info,
            iconBadgeColor: iconBadgeColor,
            positiveText: resolvedPositive,
            onPositive: onPositive,
            negativeText: negativeText,
            onNegative: onNegative));
    }

    /// <summary>
    /// Prompts for confirmation before executing a destructive action.
    /// </summary>
    public void ConfirmDestructiveAction(string title, string message, Action onConfirmed, string confirmButtonText = null) {
        if (!CanShowModals || teardownToken.IsCancellationRequested || onConfirmed == null) {
            return;
        }
        AndroidStrings strings = AndroidStrings.Active;
        ShowModal(() => OneUiModalDialog.Show(
            activity,
            string.IsNullOrWhiteSpace(title) ? strings["ConfirmDeleteTitle"] : title,
            message,
            icon: OneUiIconType.Info,
            iconBadgeColor: OneUiTheme.FunctionalRed,
            positiveText: string.IsNullOrWhiteSpace(confirmButtonText) ? strings["ConfirmDeleteActionBtn"] : confirmButtonText,
            onPositive: onConfirmed,
            negativeText: strings["CancelBtn"]));
    }

    /// <summary>
    /// Posts <paramref name="action"/> to the UI thread when the host is active, swallowing teardown races.
    /// </summary>
    public void RunOnUiThreadSafe(Action action) {
        if (action == null || !CanShowModals || teardownToken.IsCancellationRequested) {
            return;
        }
        void InvokeGuarded() {
            if (!CanShowModals || teardownToken.IsCancellationRequested) {
                return;
            }
            try {
                action();
            } catch (ObjectDisposedException) {
            } catch (WindowManagerBadTokenException) {
            }
        }
        try {
            if (activity != null) {
                activity.RunOnUiThread(InvokeGuarded);
            } else {
                uiHandler?.Post(InvokeGuarded);
            }
        } catch (ObjectDisposedException) {
        } catch (Java.Lang.IllegalStateException) {
        } catch (WindowManagerBadTokenException) {
        }
    }

    /// <summary>
    /// Executes <paramref name="action"/> synchronously on the UI thread with bounded wait and teardown cancellation.
    /// </summary>
    public void RunOnUiThreadSync(Action action, int timeoutMs = 15000, CancellationToken ct = default) {
        if (action == null) {
            return;
        }
        if (ct.IsCancellationRequested || disposed || activity == null || activity.IsFinishing || activity.IsDestroyed || teardownToken.IsCancellationRequested) {
            throw new System.OperationCanceledException(ct.IsCancellationRequested ? ct : teardownToken);
        }
        if (Looper.MainLooper == Looper.MyLooper()) {
            action();
            return;
        }
        int effectiveTimeoutMs = timeoutMs == Timeout.Infinite ? Timeout.Infinite : Math.Max(1, timeoutMs);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, teardownToken);
        using ManualResetEventSlim done = new(false);
        int doneDisposed = 0;
        bool skipped = false;
        Exception caught = null;
        void SignalDone() {
            if (Volatile.Read(ref doneDisposed) != 0) {
                return;
            }
            try { done.Set(); } catch (ObjectDisposedException) { }
        }
        activity.RunOnUiThread(() => {
            if (Volatile.Read(ref doneDisposed) != 0 || disposed || activity == null || activity.IsFinishing || activity.IsDestroyed || teardownToken.IsCancellationRequested || ct.IsCancellationRequested) {
                skipped = true;
                SignalDone();
                return;
            }
            try {
                action();
            } catch (Exception ex) {
                caught = ex;
            } finally {
                SignalDone();
            }
        });
        try {
            if (!done.Wait(effectiveTimeoutMs, linked.Token)) {
                throw new TimeoutException($"RunOnUiThreadSync timed out after {effectiveTimeoutMs}ms.");
            }
        } finally {
            Volatile.Write(ref doneDisposed, 1);
        }
        if (caught != null) {
            throw caught;
        }
        if (skipped) {
            throw new System.OperationCanceledException(ct.IsCancellationRequested ? ct : teardownToken);
        }
    }

    /// <summary>
    /// Synchronously dismisses all currently tracked live dialogs without throwing on detached windows.
    /// </summary>
    public void DismissAllSync() {
        List<Dialog> snapshot;
        lock (dialogLock) {
            snapshot = new List<Dialog>(activeDialogs.Count);
            for (int i = 0; i < activeDialogs.Count; i++) {
                if (activeDialogs[i].TryGetTarget(out Dialog dialog) && dialog != null) {
                    snapshot.Add(dialog);
                }
            }
            activeDialogs.Clear();
        }
        for (int i = 0; i < snapshot.Count; i++) {
            DismissDialogSafe(snapshot[i]);
        }
    }

    /// <summary>
    /// Marks the runner disposed and synchronously dismisses all tracked dialogs.
    /// </summary>
    public void Dispose() {
        disposed = true;
        DismissAllSync();
    }

    void AttachAutoUntrack(Dialog dialog) {
        try {
            EventHandler onDismiss = null;
            onDismiss = (_, _) => {
                try {
                    dialog.DismissEvent -= onDismiss;
                } catch {
                    // Ignore already-disposed native peer
                }
                UntrackDialog(dialog);
            };
            dialog.DismissEvent += onDismiss;
        } catch {
            UntrackDialog(dialog);
        }
    }

    static void DismissDialogSafe(Dialog dialog) {
        try {
            if (dialog != null && dialog.IsShowing) {
                dialog.Dismiss();
            }
        } catch {
            // Ignore detached or already-disposed dialog windows during teardown
        }
    }
}
