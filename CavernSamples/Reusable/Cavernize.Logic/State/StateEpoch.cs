#nullable enable

namespace Cavernize.Logic.State;

/// <summary>
/// Monotonically increasing logical clock identifying a committed <see cref="AppStateSnapshot"/> revision.
/// </summary>
/// <param name="Value">The zero-based revision counter.</param>
public readonly record struct StateEpoch(long Value) : IComparable<StateEpoch> {
    /// <summary>Initial epoch prior to any committed state mutation.</summary>
    public static StateEpoch Zero { get; } = new(0);

    /// <summary>Returns the next sequential state epoch.</summary>
    public StateEpoch Next() => new(Value + 1);

    /// <inheritdoc />
    public int CompareTo(StateEpoch other) => Value.CompareTo(other.Value);

    /// <summary>Determines whether <paramref name="left"/> precedes <paramref name="right"/>.</summary>
    public static bool operator <(StateEpoch left, StateEpoch right) => left.Value < right.Value;

    /// <summary>Determines whether <paramref name="left"/> follows <paramref name="right"/>.</summary>
    public static bool operator >(StateEpoch left, StateEpoch right) => left.Value > right.Value;

    /// <summary>Determines whether <paramref name="left"/> precedes or equals <paramref name="right"/>.</summary>
    public static bool operator <=(StateEpoch left, StateEpoch right) => left.Value <= right.Value;

    /// <summary>Determines whether <paramref name="left"/> follows or equals <paramref name="right"/>.</summary>
    public static bool operator >=(StateEpoch left, StateEpoch right) => left.Value >= right.Value;
}
