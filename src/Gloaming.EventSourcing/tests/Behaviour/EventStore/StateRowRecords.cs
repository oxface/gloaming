using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

internal sealed class StateRowRecords
    : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
{
    public override string StreamType => "ledger";

    public override StoredEventRecord ToRow(Movement @event, LedgerStream observedStream) =>
        new()
        {
            EventName = "movement",
            SchemaVersion = 1,
            Payload = JsonSerializer.SerializeToElement(@event),
        };
}
