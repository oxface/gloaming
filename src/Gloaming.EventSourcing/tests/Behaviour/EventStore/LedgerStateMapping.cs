using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public sealed class LedgerStateMapping(bool fail = false)
    : AggregateStateMapping<Ledger, BalanceRow>
{
    public override Ledger ToAggregate(BalanceRow state) =>
        new(state.LedgerId, state.Version, state.State.Deserialize<Balance>()!);

    public override BalanceRow ToRow(Ledger aggregate) =>
        fail
            ? throw new InvalidOperationException("Candidate failure.")
            : new() { State = JsonSerializer.SerializeToElement(aggregate.State) };
}
