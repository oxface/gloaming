using Gloaming.Messaging;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

public sealed class InventoryReplyPublisher(WorkflowBroker broker) : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
        broker.PublishReplyAsync(message, cancellationToken);
}
