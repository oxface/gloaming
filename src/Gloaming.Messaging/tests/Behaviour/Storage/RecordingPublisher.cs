using System.Collections.Concurrent;

namespace Gloaming.Messaging.StorageBehaviour;

// Records each message it accepts. A message is not accepted when OnPublish throws or Failing is
// set.
public sealed class RecordingPublisher : IMessagePublisher
{
    public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();
    public bool Failing { get; set; }
    public Func<OutgoingMessage, CancellationToken, Task>? OnPublish { get; init; }

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        if (OnPublish is { } callback)
            await callback(message, cancellationToken);
        if (Failing)
            throw new InvalidOperationException("The broker refused the message.");

        Messages.Enqueue(message);
    }
}
