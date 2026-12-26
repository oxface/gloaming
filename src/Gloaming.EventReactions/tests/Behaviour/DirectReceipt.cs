namespace Gloaming.EventReactions.Behaviour;

public sealed class DirectReceipt
{
    public required string Owner { get; set; }
    public Guid OrderId { get; set; }
}
