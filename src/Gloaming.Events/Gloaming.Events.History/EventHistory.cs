namespace Gloaming.Events.History;

/// <summary>Checks that a range of one stream's history is complete and in order.</summary>
public static class EventHistory
{
    /// <summary>Checks that the positions are the versions after one version through another, in
    /// order, with recorded times that never go back.</summary>
    /// <remarks>It loads and sorts nothing: pass the positions in version order. Recorded times are
    /// compared as instants, so their offsets need not be zero.</remarks>
    /// <param name="positions">The positions of the range, in version order.</param>
    /// <param name="afterVersion">The version before the first position of the range.</param>
    /// <param name="throughVersion">The version of the last position of the range.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="afterVersion"/> is negative,
    /// or <paramref name="throughVersion"/> is before it.</exception>
    /// <exception cref="EventHistoryException">The positions have a gap, a repeat or a version out
    /// of order, hold fewer or more versions than the range, or have a recorded time before the
    /// previous one.</exception>
    public static void ValidateRange(
        IEnumerable<HistoryPosition> positions,
        long afterVersion,
        long throughVersion
    )
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentOutOfRangeException.ThrowIfNegative(afterVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughVersion, afterVersion);

        long observedVersion = afterVersion;
        DateTimeOffset? previousRecordedAt = null;
        foreach (HistoryPosition current in positions)
        {
            if (observedVersion == throughVersion)
                throw new EventHistoryException(
                    EventHistoryFailure.RangeMismatch,
                    throughVersion,
                    current.StreamVersion
                );

            long expectedVersion = observedVersion + 1;
            if (current.StreamVersion != expectedVersion)
                throw new EventHistoryException(
                    EventHistoryFailure.UnexpectedVersion,
                    expectedVersion,
                    current.StreamVersion
                );
            if (previousRecordedAt is { } previous && current.RecordedAt < previous)
                throw new EventHistoryException(
                    EventHistoryFailure.RecordedTimeRegression,
                    null,
                    current.StreamVersion
                );

            observedVersion = current.StreamVersion;
            previousRecordedAt = current.RecordedAt;
        }

        if (observedVersion != throughVersion)
            throw new EventHistoryException(
                EventHistoryFailure.RangeMismatch,
                throughVersion,
                observedVersion
            );
    }
}
