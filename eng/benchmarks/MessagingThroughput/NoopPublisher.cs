using Gloaming.Messaging;

namespace MessagingThroughput;

internal sealed class NoopPublisher(Sink sink) : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        sink.Add(message.MessageId);
        return Task.CompletedTask;
    }
}
