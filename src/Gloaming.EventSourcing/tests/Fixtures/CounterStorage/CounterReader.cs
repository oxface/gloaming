using Gloaming.Events.History;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.CounterStorage;

// Reads a counter's committed state through the shared history reader. The storage tests append
// with their own stores; this reader checks what reached the custom tables.
public sealed class CounterReader(StorageDbContext database)
{
    private readonly CounterHistoryReader _historyReader = new(database);

    public async Task<CounterState?> ReadAsync(Guid id, CancellationToken cancellationToken)
    {
        var stream = await database
            .Streams.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == id, cancellationToken);
        if (stream is null)
            return null;

        IReadOnlyList<ReplayedEvent<CounterEvent>> events;
        try
        {
            events = await _historyReader.ReadAsync(stream, cancellationToken: cancellationToken);
        }
        catch (EventHistoryException exception)
        {
            throw new InvalidDataException("The counter prefix is invalid.", exception);
        }

        return new CounterState(
            stream.Id,
            stream.Version,
            CounterEvolution.Evolve(events.Select(item => item.Event)),
            stream.UpdatedAt
        );
    }
}

public sealed record CounterState(Guid Id, long Version, int Value, DateTimeOffset RecordedAt);
