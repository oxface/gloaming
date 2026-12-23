using System.Diagnostics;
using System.Text;
using Gloaming.Messaging;
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;

/// <summary>Consumer-owned native RabbitMQ acceptance and route policy.</summary>
public sealed class InventoryRabbitMqPublisher(IChannel channel) : IMessagePublisher
{
    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        if (
            message.RouteKey != "inventory.stock-issues"
            || message.MessageName
                is not ("inventory.stock-issue-recorded" or "inventory.stock-issue-declined")
            || message.SchemaVersion != 1
            || message.TenantKey is null
        )
            throw new InvalidDataException(
                "This publisher accepts tenant-scoped stock issue recorded/declined v1 only."
            );

        // The native client can replace the active context with its child send span.
        var properties = RabbitMqEnvelope.ToProperties(message, "inventory", Activity.Current);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        // The owning host enables confirmation tracking; native BasicPublishAsync then awaits acceptance
        // and throws for a nack or mandatory unroutable return. A successful socket write alone is insufficient.
        await channel.BasicPublishAsync(
            "",
            message.RouteKey,
            mandatory: true,
            properties,
            Encoding.UTF8.GetBytes(message.Payload.GetRawText()),
            bounded.Token
        );
    }
}
