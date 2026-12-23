using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.RabbitMQ;
using Gloaming.Samples.Messaging.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Gloaming.Samples.Messaging.Worker.Transport;

public sealed class RabbitMqRenderReceiver(IChannel channel, IServiceScopeFactory scopes)
{
    /// <summary>
    /// Admits trusted transport metadata and the render command before durable intake. Every
    /// permanent admission failure is an <see cref="InvalidDataException"/>.
    /// </summary>
    public static IncomingMessage Parse(BasicGetResult delivery)
    {
        IncomingMessage message;
        try
        {
            message = RabbitMqEnvelope.Read(delivery.BasicProperties, delivery.Body, "exports");
        }
        catch (RabbitMqEnvelopeException failure)
        {
            throw new InvalidDataException("The export delivery envelope is malformed.", failure);
        }

        RenderExportHandler.Validate(message);
        return message;
    }

    /// <summary>
    /// Retains and acknowledges an admitted delivery, or rejects a permanently inadmissible one
    /// without requeue and returns <see langword="null"/>. Storage and broker failures propagate
    /// with the delivery unacknowledged, so closing the channel makes it available again.
    /// </summary>
    public async Task<InboxReceiveResult?> ReceiveAsync(
        BasicGetResult delivery,
        CancellationToken cancellationToken
    )
    {
        IncomingMessage message;
        try
        {
            message = Parse(delivery);
        }
        catch (InvalidDataException)
        {
            // Redelivery cannot make this delivery admissible. The broker dead-letters it when the
            // deployment configures a dead-letter exchange; otherwise RabbitMQ discards it.
            await channel.BasicRejectAsync(
                delivery.DeliveryTag,
                requeue: false,
                cancellationToken: cancellationToken
            );
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RenderDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        InboxReceiveResult result;
        try
        {
            result = await scope
                .ServiceProvider.GetRequiredService<IInbox<RenderDbContext>>()
                .ReceiveAsync(
                    transaction.GetDbTransaction(),
                    RenderExportHandler.Subscription,
                    message,
                    cancellationToken
                );
        }
        catch (JsonException)
        {
            // The inbox refuses a payload beyond its budget before any SQL; redelivery cannot
            // make it admissible either.
            await channel.BasicRejectAsync(
                delivery.DeliveryTag,
                requeue: false,
                cancellationToken: cancellationToken
            );
            return null;
        }

        await transaction.CommitAsync(cancellationToken);
        await channel.BasicAckAsync(
            delivery.DeliveryTag,
            multiple: false,
            cancellationToken: cancellationToken
        );
        return result;
    }
}
