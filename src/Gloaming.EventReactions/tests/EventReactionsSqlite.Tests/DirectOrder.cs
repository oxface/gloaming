using Gloaming.EventReactions.ReactionEvents;

namespace Gloaming.EventReactions.Sqlite.Tests;

public sealed class DirectOrder : OwnedEntity
{
    private DirectOrder() { }

    public PendingEvents Events { get; } = new();

    public Guid Id { get; private set; }
    public decimal Amount { get; private set; }
    public bool Submitted { get; private set; }
    public long Version { get; private set; }

    public static DirectOrder Draft(string owner, Guid id, decimal amount)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        return new()
        {
            Owner = owner,
            Id = id,
            Amount = amount,
            Version = 1,
        };
    }

    public void Submit()
    {
        if (Submitted)
            throw new InvalidOperationException("This order was already submitted.");

        Submitted = true;
        Version = checked(Version + 1);
        Events.Raise(new OrderSubmitted(Id, Amount));
    }

    public void Delete()
    {
        if (!Submitted)
            throw new InvalidOperationException(
                "This example deletes previously submitted orders."
            );

        Events.Raise(new OrderDeleted(Id, Amount));
    }
}
