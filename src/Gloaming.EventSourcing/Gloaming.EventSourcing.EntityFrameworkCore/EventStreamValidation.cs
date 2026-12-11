namespace Gloaming.EventSourcing.EntityFrameworkCore;

internal static class EventStreamValidation
{
    internal static void ValidateExistingStream(IEventStreamRecord stream, string streamType)
    {
        if (
            stream.StreamType != streamType
            || stream.ConcurrencyStamp == Guid.Empty
            || !IsExistingStream(stream)
        )
            throw new InvalidDataException(
                "The observed stream type/version/timestamps are invalid."
            );
    }

    // An existing stream has at least one event and an ordered UTC creation/update timeline.
    internal static bool IsExistingStream(IEventStreamRecord stream) =>
        stream.Version >= 1 && HasUtcTimeline(stream);

    internal static bool HasUtcTimeline(IEventStreamRecord stream) =>
        stream.CreatedAt.Offset == TimeSpan.Zero
        && stream.UpdatedAt.Offset == TimeSpan.Zero
        && stream.CreatedAt <= stream.UpdatedAt;
}
