namespace Gloaming.Messaging;

/// <summary>What planning does with occurrences that passed before it staged them.</summary>
public sealed class MissedOccurrences
{
    private MissedOccurrences(MissedOccurrencePolicy policy, int? maximum) =>
        (Policy, Maximum) = (policy, maximum);

    /// <summary>Omits them. An occurrence that is already staged is kept.</summary>
    public static MissedOccurrences Skip { get; } = new(MissedOccurrencePolicy.Skip, null);

    /// <summary>Stages only the latest one up to a fixed cutoff, once a bounded scan has reached
    /// it.</summary>
    public static MissedOccurrences Coalesce { get; } = new(MissedOccurrencePolicy.Coalesce, null);

    /// <summary>Stages them from the earliest, at most <paramref name="maximum"/> per planning call
    /// including the next future occurrence.</summary>
    /// <param name="maximum">The most occurrences one planning call stages, at least 1.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximum"/> is less than
    /// 1.</exception>
    public static MissedOccurrences CatchUp(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);

        return new(MissedOccurrencePolicy.CatchUp, maximum);
    }

    internal MissedOccurrencePolicy Policy { get; }

    // The most occurrences one planning call stages, where the policy sets one.
    internal int? Maximum { get; }

    internal bool Admits(int staged) => Maximum is not { } maximum || staged < maximum;
}
