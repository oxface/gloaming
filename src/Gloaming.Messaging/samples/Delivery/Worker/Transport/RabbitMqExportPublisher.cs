using System.Diagnostics;
using System.Text;
using Gloaming.Messaging;
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Gloaming.Samples.Messaging.Worker.Transport;

// Logical routing is consumer policy; the physical queue is explicitly configured.
public sealed class RabbitMqExportPublisher(IChannel channel, string queue) : IMessagePublisher
{
    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        if (
            message.RouteKey != "exports.render"
            || message.MessageName != "exports.render"
            || message.SchemaVersion is not (1 or 2)
        )
            throw new InvalidDataException(
                "Only exports.render v1/v2 is routed by this publisher."
            );

        // The native client can replace the active context with its child send span.
        var properties = RabbitMqEnvelope.ToProperties(message, "exports", Activity.Current);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        await channel.BasicPublishAsync(
            "",
            queue,
            mandatory: true,
            properties,
            Encoding.UTF8.GetBytes(message.Payload.GetRawText()),
            bounded.Token
        );
    }
}
