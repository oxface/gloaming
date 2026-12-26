namespace Gloaming.Samples.Messaging.FirstOutbox;

public sealed class Order
{
    public required Guid Id { get; init; }
    public required int Quantity { get; init; }
}
