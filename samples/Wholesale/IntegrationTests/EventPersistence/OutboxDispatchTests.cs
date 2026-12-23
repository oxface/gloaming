using System.Text;
using System.Text.Json;
using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;
using Gloaming.Tests.Infrastructure;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Gloaming.Samples.Wholesale.IntegrationTests.EventPersistence;

// Composes: the Messaging outbox and RabbitMQ transport, EventSourcing and Tenancy.
public sealed class OutboxDispatchTests(PostgreSqlFixture postgres, RabbitMqFixture broker)
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
{
    private const string Organization = "wholesale-alpha";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExecutableOutboxJourneyKeepsProducerAndBrokerSetupExplicit()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var brokerConnection = await ConnectAsync();
        await using var channel = await ChannelAsync(brokerConnection);
        await DeclareAsync(channel);
        using var output = new StringWriter();
        await OutboxJourney.RunAsync(connection, new Uri(broker.ConnectionString), output, Token);
        Assert.Contains("RabbitMQ dispatch=Published", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            2m,
            (await ReceiveAsync(channel)).Payload.GetProperty("quantity").GetDecimal()
        );
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory
        {
            Uri = new Uri(broker.ConnectionString),
            AutomaticRecoveryEnabled = false,
        }.CreateConnectionAsync(Token);

    private static Task<IChannel> ChannelAsync(IConnection connection) =>
        connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true
            ),
            Token
        );

    private static async Task DeclareAsync(IChannel channel)
    {
        await channel.QueueDeclareAsync(
            "inventory.reservation-outcomes",
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: Token
        );
        await channel.QueuePurgeAsync("inventory.reservation-outcomes", Token);
    }

    private static async Task<(
        string MessageId,
        string? CorrelationId,
        string Owner,
        JsonElement Payload
    )> ReceiveAsync(IChannel channel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        BasicGetResult? delivery;
        while (
            (
                delivery = await channel.BasicGetAsync(
                    "inventory.reservation-outcomes",
                    autoAck: false,
                    timeout.Token
                )
            )
                is null
        )
            await Task.Delay(10, timeout.Token);
        using var payload = JsonDocument.Parse(delivery.Body);
        var result = (
            delivery.BasicProperties.MessageId!,
            delivery.BasicProperties.CorrelationId,
            Encoding.UTF8.GetString((byte[])delivery.BasicProperties.Headers!["tenant-key"]!),
            payload.RootElement.Clone()
        );
        // A transport observer only. The inbox slice will ACK after committed durable intake/business effects.
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, timeout.Token);
        return result;
    }
}
