using Gloaming.Events.History;

namespace Gloaming.Events.History.Tests;

public sealed class HistoryTests
{
    private static readonly DateTimeOffset StartedAt = new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 3, 2, 3)]
    [InlineData(1, 1, 2, 1)]
    [InlineData(2, 1, 1, 2)]
    [InlineData(1, 0, 2, 0)]
    public void Versions_GappedRepeatedOrReordered_AreRejected(
        long first,
        long second,
        long expected,
        long observed
    )
    {
        var failure = Assert.Throws<EventHistoryException>(() =>
            EventHistory.ValidateRange([new(first, StartedAt), new(second, StartedAt)], 0, 2)
        );
        Assert.Equal(EventHistoryFailure.UnexpectedVersion, failure.Reason);
        Assert.Equal(expected, failure.ExpectedVersion);
        Assert.Equal(observed, failure.ObservedVersion);
    }

    [Theory]
    [InlineData(3, 2, 2)]
    [InlineData(1, 2, 2)]
    [InlineData(2, 0, 0)]
    [InlineData(long.MaxValue, 2, 2)]
    public void RowCount_DifferentFromTheRequestedRange_IsRejected(
        long throughVersion,
        int count,
        long observed
    )
    {
        var positions = Enumerable
            .Range(1, count)
            .Select(version => new HistoryPosition(version, StartedAt));
        var failure = Assert.Throws<EventHistoryException>(() =>
            EventHistory.ValidateRange(positions, 0, throughVersion)
        );
        Assert.Equal(EventHistoryFailure.RangeMismatch, failure.Reason);
        Assert.Equal(throughVersion, failure.ExpectedVersion);
        Assert.Equal(observed, failure.ObservedVersion);
    }

    [Fact]
    public void Range_AfterNonzeroVersionWithEqualRecordedTimes_IsAccepted()
    {
        EventHistory.ValidateRange([new(43, StartedAt), new(44, StartedAt)], 42, 44);
    }

    [Fact]
    public void RecordedTimes_WithDifferentOffsets_CompareAsInstants()
    {
        EventHistory.ValidateRange(
            [
                new(43, StartedAt.ToOffset(TimeSpan.FromHours(2))),
                new(44, StartedAt.AddMinutes(1).ToOffset(TimeSpan.FromHours(-3))),
            ],
            42,
            44
        );
    }

    [Fact]
    public void RecordedTime_EarlierThanThePreviousOne_IsRejectedAtItsVersion()
    {
        var failure = Assert.Throws<EventHistoryException>(() =>
            EventHistory.ValidateRange(
                [new(43, StartedAt.AddSeconds(10)), new(44, StartedAt.AddSeconds(9))],
                42,
                44
            )
        );
        Assert.Equal(EventHistoryFailure.RecordedTimeRegression, failure.Reason);
        Assert.Null(failure.ExpectedVersion);
        Assert.Equal(44, failure.ObservedVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    public void EmptyRange_AtAnyBoundary_NeedsNoPositions(long boundary)
    {
        EventHistory.ValidateRange([], boundary, boundary);
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(2, 1)]
    public void RangeBounds_NegativeOrInverted_AreArgumentErrors(
        long afterVersion,
        long throughVersion
    )
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EventHistory.ValidateRange([], afterVersion, throughVersion)
        );
    }

    [Fact]
    public void MaximumVersion_WithAnExcessRow_IsRejectedWithoutOverflow()
    {
        EventHistory.ValidateRange(
            [new(long.MaxValue, StartedAt)],
            long.MaxValue - 1,
            long.MaxValue
        );
        var failure = Assert.Throws<EventHistoryException>(() =>
            EventHistory.ValidateRange(
                [new(long.MaxValue, StartedAt), new(long.MaxValue, StartedAt)],
                long.MaxValue - 1,
                long.MaxValue
            )
        );
        Assert.Equal(EventHistoryFailure.RangeMismatch, failure.Reason);
        Assert.Equal(long.MaxValue, failure.ExpectedVersion);
        Assert.Equal(long.MaxValue, failure.ObservedVersion);
    }

    [Fact]
    public void Positions_DuringValidation_AreEnumeratedOnce()
    {
        int enumerations = 0;
        IEnumerable<HistoryPosition> Positions()
        {
            if (++enumerations > 1)
                throw new InvalidOperationException("The consumer range was enumerated again.");
            yield return new(1, StartedAt);
            yield return new(2, StartedAt.AddSeconds(10));
        }
        EventHistory.ValidateRange(Positions(), 0, 2);
        Assert.Equal(1, enumerations);
    }
}
