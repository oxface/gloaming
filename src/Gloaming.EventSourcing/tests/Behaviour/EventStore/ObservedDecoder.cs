using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The ledger's history reader, counting the events it decodes.
public sealed class ObservedDecoder(
    LedgerDatabase database,
    bool returnNull = false,
    CancellationTokenSource? cancellation = null
) : EventHistoryReader<Movement, LedgerStream, StoredEventRecord>(database, "ledger")
{
    public int DecodedCount { get; private set; }

    protected override Movement DecodeEvent(StoredEventRecord record)
    {
        DecodedCount++;
        cancellation?.Cancel();
        if (returnNull && record.StreamVersion == 2)
            return null!;
        if (record.EventName != "movement" || record.SchemaVersion != 1)
            throw new InvalidDataException("Unknown schema.");

        return record.Payload.Deserialize<Movement>()!;
    }
}
