using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Deliberately violates the read contract to retain independent rebuilder-boundary proofs.
public sealed class FaultyLedgerHistoryReader(
    IEventHistoryReader<Movement, LedgerStream> reader,
    string? fault
) : IEventHistoryReader<Movement, LedgerStream>
{
    public async Task<IReadOnlyList<ReplayedEvent<Movement>>> ReadAsync(
        LedgerStream observedStream,
        long? throughVersion = null,
        CancellationToken cancellationToken = default
    )
    {
        var events = (
            await reader.ReadAsync(observedStream, throughVersion, cancellationToken)
        ).ToList();
        if (fault == "gap")
            events.RemoveAt(0);
        if (fault == "order")
            events.Reverse();
        if (fault == "duplicate")
            events[1] = events[0];
        if (fault == "regression")
            events[0] = events[0] with { RecordedAt = events[1].RecordedAt.AddTicks(1) };
        if (fault == "tail")
            events.RemoveAt(events.Count - 1);
        if (fault == "extra")
            events.Add(events[^1] with { StreamVersion = events[^1].StreamVersion + 1 });
        if (fault == "time")
            events[0] = events[0] with { RecordedAt = observedStream.CreatedAt.AddMinutes(-1) };
        if (fault == "offset")
            events[0] = events[0] with
            {
                RecordedAt = events[0].RecordedAt.ToOffset(TimeSpan.FromHours(1)),
            };
        if (fault == "null")
            events[0] = events[0] with { Event = null! };
        return fault == "null-list" ? null! : events;
    }
}
