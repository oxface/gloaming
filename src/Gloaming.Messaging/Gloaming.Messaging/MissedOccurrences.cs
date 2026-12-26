namespace Gloaming.Messaging;

/// <summary>What planning does with occurrences that passed before it staged them.</summary>
public sealed class MissedOccurrences
{
    private MissedOccurrences(MissedOccurrencePolicy policy, int? maxCount) =>
        (Policy, MaxCount) = (policy, maxCount);

    /// <summary>Omits them, but keeps an occurrence that is already staged.</summary>
    public static MissedOccurrences Skip { get; } = new(MissedOccurrencePolicy.Skip, null);

    /// <summary>Stages only the latest one up to a fixed cutoff, once a bounded scan has reached
    /// it.</summary>
    public static MissedOccurrences Coalesce { get; } = new(MissedOccurrencePolicy.Coalesce, null);

    /// <summary>Stages them from the earliest, at most <paramref name="maxCount"/> per planning call
    /// including the next future occurrence.</summary>
    /// <param name="maxCount">The most occurrences one planning call stages, at least 1.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than
    /// 1.</exception>
    public static MissedOccurrences CatchUp(int maxCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        return new(MissedOccurrencePolicy.CatchUp, maxCount);
    }

    internal MissedOccurrencePolicy Policy { get; }

    // The most occurrences one planning call stages, where the policy sets one.
    internal int? MaxCount { get; }

    internal bool Admits(int staged) => MaxCount is not { } maxCount || staged < maxCount;
}
