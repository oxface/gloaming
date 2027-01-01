using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// A consumer's own reader that implements ReadAsync alone, so a part comes from the default bodies.
internal sealed class WholeHistoryReader(IEventHistoryReader<Movement, LedgerStream> reader)
    : IEventHistoryReader<Movement, LedgerStream>
{
    // The last version that each call asked for.
    public List<long?> Calls { get; } = [];

    public Task<IReadOnlyList<ReplayedEvent<Movement>>> ReadAsync(
        LedgerStream observedStream,
        long? throughVersion = null,
        CancellationToken cancellationToken = default
    )
    {
        Calls.Add(throughVersion);
        return reader.ReadAsync(observedStream, throughVersion, cancellationToken);
    }
}
