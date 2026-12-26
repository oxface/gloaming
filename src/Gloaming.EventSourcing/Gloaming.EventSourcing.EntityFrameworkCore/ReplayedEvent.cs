namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>One decoded event of a stream, with its version and recorded time.</summary>
/// <typeparam name="TEvent">The type that the events share.</typeparam>
/// <param name="StreamVersion">The event's position in its stream.</param>
/// <param name="RecordedAt">The UTC time of the append that added the event, not its commit
/// time.</param>
/// <param name="Event">The decoded event.</param>
public sealed record ReplayedEvent<TEvent>(
    long StreamVersion,
    DateTimeOffset RecordedAt,
    TEvent Event
)
    where TEvent : class
{
    /// <summary>Names the event's place in the stream without the event.</summary>
    /// <returns>The stream version and append time.</returns>
    public override string ToString() =>
        $"{nameof(ReplayedEvent<>)} {{ {nameof(StreamVersion)} = {StreamVersion}, {nameof(RecordedAt)} = {RecordedAt} }}";
}
