using System.Diagnostics.CodeAnalysis;
using Gloaming.Events.History;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// Header values captured before history is read, so validation never observes a newer header.
internal readonly record struct CapturedPrefix(
    long ThroughVersion,
    long HeadVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
)
{
    internal static CapturedPrefix Capture(
        IEventStreamRecord observedStream,
        long throughVersion
    ) =>
        new(
            throughVersion,
            observedStream.Version,
            observedStream.CreatedAt,
            observedStream.UpdatedAt
        );

    // Positions 1 through ThroughVersion: contiguous and ordered by Events.History, then UTC
    // times inside the captured header's endpoints. The head endpoint applies to a complete prefix.
    internal void Validate(IReadOnlyList<HistoryPosition> positions)
    {
        EventHistory.ValidateRange(positions, 0, ThroughVersion);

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
            !positions[0].RecordedAt.EqualsExact(CreatedAt)
            || (ThroughVersion == HeadVersion && !positions[^1].RecordedAt.EqualsExact(UpdatedAt))
        )
            ThrowTimestampMismatch();
    }

    [DoesNotReturn]
    private static void ThrowTimestampMismatch() =>
        throw new InvalidDataException("History timestamps differ from the observed stream.");
}
