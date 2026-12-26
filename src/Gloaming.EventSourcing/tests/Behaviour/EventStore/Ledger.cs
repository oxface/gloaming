using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public sealed class Ledger(Guid id, long version, Balance? state)
    : EventSourcedAggregate<Balance, Movement>(id, version, state)
{
    public static Ledger Create(Guid id)
    {
        var ledger = new Ledger(id, 0, null);
        ledger.Move(10);
        return ledger;
    }

    public void Move(int amount) => ApplyChanges([new(amount)]);

    public static Balance Fold(IEnumerable<Movement> events) =>
        new(events.Sum(item => item.Amount));

    protected override Balance Evolve(Balance? state, IReadOnlyList<Movement> events) =>
        new((state?.Amount ?? 0) + events.Sum(item => item.Amount));

    protected override void ValidateCandidate(Balance candidate)
    {
        if (candidate.Amount < 0)
            throw new InvalidOperationException("Insufficient balance.");
    }
}
