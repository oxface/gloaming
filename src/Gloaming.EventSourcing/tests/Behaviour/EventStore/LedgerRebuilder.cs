using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public sealed class LedgerRebuilder(
    LedgerDatabase database,
    string? fault = null,
    bool failCandidate = false
)
    : AggregateRebuilder<Ledger, Movement, LedgerStream, BalanceRow>(
        database,
        "ledger",
        new LedgerStateMapping(failCandidate),
        new FaultyLedgerHistoryReader(new LedgerHistoryReader(database), fault)
    )
{
    protected override Ledger Rehydrate(LedgerStream header, IReadOnlyList<Movement> events)
    {
        var aggregate = new Ledger(
            fault == "identity" ? Guid.NewGuid() : header.Id,
            fault == "version" ? header.Version - 1 : header.Version,
            Ledger.Fold(events)
        );
        if (fault == "pending")
            aggregate.Move(1);
        return aggregate;
    }
}
