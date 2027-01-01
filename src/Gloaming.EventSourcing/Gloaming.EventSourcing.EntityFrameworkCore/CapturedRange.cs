using System.Diagnostics.CodeAnalysis;
using Gloaming.Events.History;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// Header values captured before history is read, so validation never observes a newer header.
internal readonly record struct CapturedRange(
    long AfterVersion,
    long ThroughVersion,
    long HeadVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
)
{
    internal static CapturedRange Capture(
        IEventStreamRecord observedStream,
        long afterVersion,
        long throughVersion
    ) =>
        new(
            afterVersion,
            throughVersion,
            observedStream.Version,
            observedStream.CreatedAt,
            observedStream.UpdatedAt
        );

    // The positions after AfterVersion through ThroughVersion: contiguous and ordered by
    // Events.History, then UTC times inside the captured header's endpoints. Each endpoint applies
    // to a range that reaches it.
    internal void Validate(IReadOnlyList<HistoryPosition> positions)
    {
        EventHistory.ValidateRange(positions, AfterVersion, ThroughVersion);

        foreach (var position in positions)
        {
            if (
                position.RecordedAt.Offset != TimeSpan.Zero
                || position.RecordedAt < CreatedAt
                || position.RecordedAt > UpdatedAt
            )
                ThrowTimestampMismatch();
        }

        if (
            (AfterVersion == 0 && !positions[0].RecordedAt.EqualsExact(CreatedAt))
            || (ThroughVersion == HeadVersion && !positions[^1].RecordedAt.EqualsExact(UpdatedAt))
        )
            ThrowTimestampMismatch();
    }

    [DoesNotReturn]
    private static void ThrowTimestampMismatch() =>
        throw new InvalidDataException("History timestamps differ from the observed stream.");
}
