using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Messaging.Worker.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Gloaming.Samples.Messaging.Worker;

internal sealed partial class RabbitMqIntakeWorker(
    BrokerSession broker,
    IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime,
    ILogger<RabbitMqIntakeWorker> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var receiver = new RabbitMqRenderReceiver(broker.Channel, scopes);
            while (!stoppingToken.IsCancellationRequested)
            {
                var delivery = await broker.Channel.BasicGetAsync(
                    broker.Queue,
                    autoAck: false,
                    stoppingToken
                );
                if (delivery is null)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
                    continue;
                }

                // The adapter commits retained intake before acknowledging this delivery, or
                // rejects permanently inadmissible work without requeue so later work proceeds.
                var result = await receiver.ReceiveAsync(delivery, stoppingToken);
                if (result is { } retained)
                    DeliveryAccepted(logger, delivery.BasicProperties.MessageId, retained);
                else
                    DeliveryRejected(logger, Identity(delivery));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception failure)
        {
            // Storage and broker failures are not acknowledged or discarded. Closing this
            // process's channel requeues the delivery; a supervisor owns restart policy.
            IntakeFailed(logger, failure);
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Delivery {MessageId} retained and acknowledged: {Result}."
    )]
    private static partial void DeliveryAccepted(
        ILogger logger,
        string? messageId,
        InboxReceiveResult result
    );

    // Telemetry carries only a parsed delivery identity, never headers, payload or failure text.
    private static Guid? Identity(BasicGetResult delivery) =>
        Guid.TryParse(delivery.BasicProperties.MessageId, out Guid id) ? id : null;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delivery {MessageId} rejected without requeue: permanent admission failure."
    )]
    private static partial void DeliveryRejected(ILogger logger, Guid? messageId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Intake stopped. Unacknowledged work remains recoverable after channel closure."
    )]
    private static partial void IntakeFailed(ILogger logger, Exception failure);
}
