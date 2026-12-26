using System.Collections.Concurrent;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

public sealed class RecordingPublisher : IMessagePublisher
{
    public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();
    public Func<OutgoingMessage, CancellationToken, Task>? OnPublish { get; set; }

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        Messages.Enqueue(message);
        if (OnPublish is { } callback)
            await callback(message, cancellationToken);
    }
}
