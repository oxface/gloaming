using System.Collections.Concurrent;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class OtherPublisher : IMessagePublisher
{
    public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();

    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        Messages.Enqueue(message);
        return Task.CompletedTask;
    }
}
