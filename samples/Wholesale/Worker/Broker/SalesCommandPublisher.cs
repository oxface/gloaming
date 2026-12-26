using Gloaming.Messaging;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

public sealed class SalesCommandPublisher(WorkflowBroker broker) : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
        broker.PublishCommandAsync(message, cancellationToken);
}
