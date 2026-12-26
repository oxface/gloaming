using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public sealed class LedgerStore
    : InlineStateEventStore<Ledger, Movement, LedgerStream, StoredEventRecord, BalanceRow>
{
    public LedgerStore(
        LedgerDatabase database,
        AggregateStateMapping<Ledger, BalanceRow>? mapping = null,
        TimeProvider? clock = null
    )
        : base(
            database,
            new Records(),
            mapping ?? new LedgerStateMapping(),
            clock ?? new FrozenClock()
        ) { }

    protected override LedgerStream CreateStream(Guid id) => new();

    private sealed class Records : EventRecordMapping<Movement, LedgerStream, StoredEventRecord>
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

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }
}
