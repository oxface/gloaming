using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public sealed class LedgerHistoryReader(LedgerDatabase database)
    : EventHistoryReader<Movement, LedgerStream, StoredEventRecord>(database, "ledger")
{
    protected override Movement DecodeEvent(StoredEventRecord record) =>
        record.EventName == "movement" && record.SchemaVersion == 1
            ? record.Payload.Deserialize<Movement>()!
            : throw new InvalidDataException("Unknown schema.");
}
