using System.Collections.Concurrent;
using Gloaming.Messaging;

namespace Gloaming.ContextCompositionTests;

internal sealed class RecordingPublisher : IMessagePublisher
{
    private readonly ConcurrentQueue<OutgoingMessage> _published = new();

    internal IReadOnlyCollection<OutgoingMessage> Published => _published;

    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _published.Enqueue(message);
        return Task.CompletedTask;
    }
}
