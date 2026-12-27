using Gloaming.EventReactions.ReactionEvents;

namespace Gloaming.EventReactions.Sqlite.Tests;

public sealed class DirectAllowance : OwnedEntity
{
    private DirectAllowance() { }

    public PendingEvents Events { get; } = new();

    public decimal Ceiling { get; private set; }
    public decimal Reserved { get; private set; }
    public long Version { get; private set; }

    public static DirectAllowance Open(string owner, decimal ceiling)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ceiling);

        return new()
        {
            Owner = owner,
            Ceiling = ceiling,
            Version = 1,
        };
    }

    public void Reserve(Guid order, decimal amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        decimal next = checked(Reserved + amount);
        if (next > Ceiling)
            throw new AllowanceExceededException(Ceiling, next);

        Reserved = next;
        Version = checked(Version + 1);
        Events.Raise(new AllowanceAllocated(order, amount));
    }

    public void Release(decimal amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        if (amount > Reserved)
            throw new InvalidOperationException(
                "The allocation cannot exceed the reserved allowance."
            );

        Reserved -= amount;
        Version = checked(Version + 1);
    }
}
