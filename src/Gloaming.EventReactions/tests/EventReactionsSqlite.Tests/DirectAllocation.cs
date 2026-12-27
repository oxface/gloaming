namespace Gloaming.EventReactions.Sqlite.Tests;

public sealed class DirectAllocation
{
    public required string Owner { get; set; }
    public Guid OrderId { get; set; }
    public decimal Amount { get; set; }
}
