using System.Text;
using Gloaming.Messaging;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: the Messaging inbox and outbox, RabbitMQ, EventSourcing, Tenancy and ActorIdentity.
// Protects: the workflow intake of the RabbitMQ transport.
public sealed class WorkflowTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<ReservationProof> ProofAsync() =>
        new(await WorkflowProof.CreateAsync(postgres, rabbit, Token));

    private static StartStockReservationOrder Request() =>
        ReservationTests.Request(Guid.NewGuid(), Guid.NewGuid());

    [Theory]
    [InlineData("unknown-alias")]
    [InlineData("null-body")]
    [InlineData("blank-correlation")]
    [InlineData("invalid-utf8")]
    [InlineData("unrepresentable-jsonb-string")]
    public async Task NativeMalformedIntakeIsDeadLetteredWithoutRetainingIt(string defect)
    {
        await using var proof = await ProofAsync();
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true
            ),
            Token
        );
        string queue =
            proof.Workflow.Environment["QueuePrefix"] + ".inventory.reservation-outcomes";
        string deadLetters = await BindDeadLettersAsync(channel, queue);
        var started = await proof.StartAsync(Request(), Token);
        var valid = await proof.FirstOutcomeAsync(
            started.OrderId,
            StockReservationDecision.Reserved,
            Token
        );
        var properties = new BasicProperties
        {
            MessageId = valid.MessageId.ToString("D"),
            Type = defect == "unknown-alias" ? "unknown.reply" : valid.MessageName,
            CorrelationId = defect == "blank-correlation" ? " " : valid.CorrelationId,
            Headers = new Dictionary<string, object?>
            {
                ["producer-module"] = "inventory",
                ["schema-version"] = 1,
                ["tenant-key"] = valid.TenantKey,
                ["causation-id"] = valid.CausationId,
            },
        };
        string json = valid.Payload.GetRawText();
        byte[] body = defect switch
        {
            "null-body" => "null"u8.ToArray(),
            "invalid-utf8" => [(byte)'"', 0xff, (byte)'"'],
            "unrepresentable-jsonb-string" => Encoding.UTF8.GetBytes(
                json[..^1] + ",\"sampleNote\":\"\\u0000\"}"
            ),
            _ => Encoding.UTF8.GetBytes(json),
        };
        await channel.BasicPublishAsync("", queue, mandatory: true, properties, body, Token);
        Assert.True(
            await proof.Workflow.Broker.ReceiveReservationReplyAsync(
                proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>(),
                Token
            )
        );
        Assert.False(
            await proof.Workflow.Broker.ReceiveReservationReplyAsync(
                proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>(),
                Token
            )
        );
        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(
                proof.Workflow.SalesConnection,
                "SELECT count(*) FROM sales.inbox_messages",
                Token
            )
        );
        await AssertDeadLetterAsync(channel, deadLetters, valid.MessageId);
    }

    [Fact]
    public async Task IncompatibleBrokerReplayLeavesTheOriginalReceiptAndEquivalentReplayAcknowledges()
    {
        await using var proof = await ProofAsync();
        var started = await proof.StartAsync(Request(), Token);
        var original = await proof.FirstOutcomeAsync(
            started.OrderId,
            StockReservationDecision.Reserved,
            Token
        );
        var incompatible = await proof.FirstOutcomeAsync(
            started.OrderId,
            StockReservationDecision.NotFound,
            Token,
            original.MessageId
        );
        var scopes = proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>();
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        string deadLetters = await BindDeadLettersAsync(
            channel,
            proof.Workflow.Environment["QueuePrefix"] + ".inventory.reservation-outcomes"
        );

        await proof.PublishOutcomeAsync(original, Token);
        Assert.True(await proof.Workflow.Broker.ReceiveReservationReplyAsync(scopes, Token));
        await proof.PublishOutcomeAsync(incompatible, Token);
        Assert.True(await proof.Workflow.Broker.ReceiveReservationReplyAsync(scopes, Token));
        Assert.False(await proof.Workflow.Broker.ReceiveReservationReplyAsync(scopes, Token));
        await AssertDeadLetterAsync(channel, deadLetters, original.MessageId);
        await proof.PublishOutcomeAsync(original, Token);
        Assert.True(await proof.Workflow.Broker.ReceiveReservationReplyAsync(scopes, Token));
        Assert.False(await proof.Workflow.Broker.ReceiveReservationReplyAsync(scopes, Token));
        Assert.Null(await channel.BasicGetAsync(deadLetters, autoAck: true, Token));

        Assert.Equal(
            InboxProcessingResult.Processed,
            await proof.Workflow.ProcessAsync<SalesDbContext>(
                StockReservationReplyAdmission.Subscription,
                Token
            )
        );
        Assert.Equal(
            StockReservationOrderStatus.AwaitingSecond,
            (await proof.ReadAsync(started.OrderId, Token))!.Status
        );
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory { Uri = new Uri(rabbit.ConnectionString) }.CreateConnectionAsync(
            Token
        );

    private static async Task<string> BindDeadLettersAsync(IChannel channel, string source)
    {
        string deadLetters = source + ".dead";
        await channel.ExchangeDeclareAsync(
            deadLetters,
            "fanout",
            autoDelete: true,
            cancellationToken: Token
        );
        await channel.QueueDeclareAsync(
            deadLetters,
            durable: false,
            exclusive: true,
            autoDelete: true,
            cancellationToken: Token
        );
        await channel.QueueBindAsync(deadLetters, deadLetters, "", cancellationToken: Token);

        // Only the proof's disposable route is replaced; the sample setup leaves DLX to operators.
        await channel.QueueDeleteAsync(source, cancellationToken: Token);
        await channel.QueueDeclareAsync(
            source,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-dead-letter-exchange"] = deadLetters },
            cancellationToken: Token
        );
        return deadLetters;
    }

    private static async Task AssertDeadLetterAsync(IChannel channel, string queue, Guid messageId)
    {
        BasicGetResult? delivery = null;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        await WorkflowProof.EventuallyAsync(
            async () =>
                (delivery = await channel.BasicGetAsync(queue, autoAck: true, bounded.Token))
                    is not null,
            bounded.Token
        );
        Assert.Equal(messageId.ToString("D"), delivery!.BasicProperties.MessageId);
    }

    [Fact]
    public async Task FailedIntakeCommitLeavesNoReceiptAndRequeuesUntilCommitSucceeds()
    {
        await using var proof = await ProofAsync();
        var scopes = proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>();
        _ = await proof.StartAsync(Request(), Token);
        Assert.Equal(
            OutboxDispatchResult.Published,
            await proof.Workflow.DispatchAsync<SalesDbContext>(Token)
        );
        await WorkflowProof.SqlAsync(
            proof.Workflow.InventoryConnection,
            """
            CREATE FUNCTION inventory.fail_intake_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION USING ERRCODE = '40001', MESSAGE = 'Synthetic intake commit failure';
            END $$;
            CREATE CONSTRAINT TRIGGER fail_intake_commit AFTER INSERT ON inventory.inbox_messages
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION inventory.fail_intake_commit();
            """,
            Token
        );
        var failure = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            proof.Workflow.Broker.ReceiveReservationAsync(scopes, Token)
        );
        Assert.Equal(Npgsql.PostgresErrorCodes.SerializationFailure, failure.SqlState);
        const string count = "SELECT count(*) FROM inventory.inbox_messages";
        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(proof.Workflow.InventoryConnection, count, Token)
        );

        await WorkflowProof.SqlAsync(
            proof.Workflow.InventoryConnection,
            "DROP TRIGGER fail_intake_commit ON inventory.inbox_messages",
            Token
        );
        Assert.True(await proof.Workflow.Broker.ReceiveReservationAsync(scopes, Token));
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(proof.Workflow.InventoryConnection, count, Token)
        );
        Assert.False(await proof.Workflow.Broker.ReceiveReservationAsync(scopes, Token));
    }
}
