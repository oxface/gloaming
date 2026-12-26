using Gloaming.Messaging;

namespace Gloaming.Samples.Messaging.FirstOutbox;

// Stands for your broker client. Return only when the broker has accepted the message, and let its
// exceptions through: a normal return is recorded as published.
public sealed class ConsolePublisher : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        Console.WriteLine($"{message.RouteKey}: {message.MessageName} {message.Payload}");
        return Task.CompletedTask;
    }
}
