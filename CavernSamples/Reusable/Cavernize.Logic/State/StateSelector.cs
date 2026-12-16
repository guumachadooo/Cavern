#nullable enable

namespace Cavernize.Logic.State;

/// <summary>Pure state transition delegate transforming the current state into a new immutable state.</summary>
/// <typeparam name="TState">The immutable state snapshot type.</typeparam>
/// <param name="current">Current state snapshot.</param>
/// <returns>Next immutable state snapshot.</returns>
public delegate TState StateReducer<TState>(TState current);

/// <summary>Disposable handle representing an active subscription on <see cref="AppStateStore"/>.</summary>
public sealed class StateSubscription : IDisposable {
    Action? onDispose;

    /// <summary>Initializes a subscription handle invoking <paramref name="onDispose"/> once upon disposal.</summary>
    public StateSubscription(Action onDispose) {
        this.onDispose = onDispose ?? throw new ArgumentNullException(nameof(onDispose));
    }

    /// <summary>Unregisters the underlying state observer idempotently.</summary>
    public void Dispose() {
        Action? callback = Interlocked.Exchange(ref onDispose, null);
        callback?.Invoke();
    }
}

/// <summary>Selector utilities for distinct slice projection and change detection.</summary>
public static class StateSelector {
    /// <summary>Returns the validated selector delegate for distinct slice projection.</summary>
    public static Func<TState, TSelected> SelectDistinct<TState, TSelected>(Func<TState, TSelected> selector) =>
        selector ?? throw new ArgumentNullException(nameof(selector));

    /// <summary>
    /// Evaluates <paramref name="selector"/> against <paramref name="previous"/> and <paramref name="current"/>
    /// and reports whether the projected value changed according to <paramref name="comparer"/>.
    /// </summary>
    public static bool SelectDistinct<TState, TSelected>(
        TState previous,
        TState current,
        Func<TState, TSelected> selector,
        out TSelected nextValue,
        IEqualityComparer<TSelected>? comparer = null) {
        if (selector is null) {
            throw new ArgumentNullException(nameof(selector));
        }

        TSelected previousValue = selector(previous);
        nextValue = selector(current);
        IEqualityComparer<TSelected> effectiveComparer = comparer ?? EqualityComparer<TSelected>.Default;
        return !effectiveComparer.Equals(previousValue, nextValue);
    }
}
