using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Samples.Messaging.Worker.Transport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;
using static Gloaming.Messaging.Delivery.IntegrationTests.Rendering.AdoptionTests;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

[Collection("Rendering")]
public sealed class BrokerTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string ValidV1 =
        "{\"ExportRequestId\":\"a1fbbfda-a359-4f29-9bc6-f8c9349f515c\",\"Pages\":3}";

    private const string Oversize = "oversize";

    [Theory]
    [InlineData(
        "exports",
        3,
        "{\"ExportRequestId\":\"a1fbbfda-a359-4f29-9bc6-f8c9349f515c\",\"PageCount\":3}"
    )]
    [InlineData("exports", 2, "{}")]
    [InlineData("exports", 2, ValidV1)]
    [InlineData("exports", 1, "{not json")]
    [InlineData("billing", 1, ValidV1)]
    [InlineData(
        "exports",
        1,
        "{\"ExportRequestId\":\"a1fbbfda-a359-4f29-9bc6-f8c9349f515c\",\"Pages\":3,\"Note\":1e131072}"
    )]
    [InlineData(
        "exports",
        1,
        "{\"ExportRequestId\":\"a1fbbfda-a359-4f29-9bc6-f8c9349f515c\",\"Pages\":3,\"Note\":0e1073741824}"
    )]
    [InlineData(
        "exports",
        1,
        "{\"ExportRequestId\":\"a1fbbfda-a359-4f29-9bc6-f8c9349f515c\",\"Pages\":3,\"Note\":\"\\u0000\"}"
    )]
    [InlineData("exports", 1, ValidV1, "conver\0sation")]
    // Latin-1 writes ÿ as the lone byte 0xFF, which is invalid UTF-8 inside a JSON string.
    [InlineData(
        "exports",
        1,
        "{\"ExportRequestId\":\"a1fbbfda-a359-4f29-9bc6-f8c9349f515c\",\"Pages\":3,\"Note\":\"\u00ff\"}",
        null,
        true
    )]
    // A well-formed, admissible envelope one byte beyond the inbox's budget.
    [InlineData("exports", 1, Oversize)]
    public async Task PermanentlyInadmissibleBrokerWorkIsRejectedWithoutRequeueAndLaterWorkProceeds(
        string producer,
        int schema,
        string json,
        string? correlation = null,
        bool latin1Body = false
    )
    {
        string receiver = await ReceiverAsync();
        await using var connection = await ConnectAsync();
        await using var channel = await ChannelAsync(connection);
        // The deployment, not the sample, owns this dead-letter route for rejected deliveries.
        string deadLetters = await QueueAsync(channel);
        string queue = await QueueAsync(
            channel,
            new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = deadLetters,
            }
        );
        bool oversize = json == Oversize;
        if (oversize)
        {
            string prefix = ValidV1[..^1] + ",\"Note\":\"";
            json =
                prefix
                + new string('x', JsonAdmission.DefaultMaximumBytes + 1 - prefix.Length - 2)
                + "\"}";
        }

        string id = Guid.NewGuid().ToString();
        var properties = new BasicProperties
        {
            Persistent = true,
            MessageId = id,
            Type = "exports.render",
            CorrelationId = correlation,
            Headers = new Dictionary<string, object?>
            {
                ["producer-module"] = producer,
                ["schema-version"] = schema,
            },
        };
        byte[] body = latin1Body
            ? System.Text.Encoding.Latin1.GetBytes(json)
            : System.Text.Encoding.UTF8.GetBytes(json);
        await channel.BasicPublishAsync("", queue, true, properties, body, Token);
        var valid = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(Guid.NewGuid(), 3),
            new JsonSerializerOptions()
        );
        await new RabbitMqExportPublisher(channel, queue).PublishAsync(valid, Token);
        var services = new ServiceCollection();
        InboxTestHost.Register(services, receiver);
        await using var provider = services.BuildServiceProvider();
        var intake = new RabbitMqRenderReceiver(
            channel,
            provider.GetRequiredService<IServiceScopeFactory>()
        );
        var rejected = await DeliveryAsync(channel, queue);
        Assert.Null(await intake.ReceiveAsync(rejected, Token));
        if (oversize)
            Assert.Equal(id, RabbitMqRenderReceiver.Parse(rejected).MessageId.ToString());
        else
            Assert.Throws<InvalidDataException>(() => RabbitMqRenderReceiver.Parse(rejected));
        await using (var read = DeliveryRows.Create(receiver))
            Assert.Empty(await read.Set<InboxRow>().ToArrayAsync(Token));
        await using (var read = RenderDbContext.Create(receiver))
            Assert.Empty(await read.Set<RenderJob>().ToArrayAsync(Token));

        // Later work is not blocked behind the rejected delivery.
        var next = await DeliveryAsync(channel, queue);
        Assert.Equal(valid.MessageId.ToString(), next.BasicProperties.MessageId);
        Assert.Equal(InboxReceiveResult.Queued, await intake.ReceiveAsync(next, Token));
        await channel.CloseAsync(
            200,
            "proof no redelivery",
            abort: false,
            cancellationToken: Token
        );
        await using var recovered = await ChannelAsync(connection);
        Assert.Null(await recovered.BasicGetAsync(queue, autoAck: false, Token));
        var retained = await DeliveryAsync(recovered, deadLetters);
        Assert.Equal(id, retained.BasicProperties.MessageId);
        Assert.Equal(body, retained.Body.ToArray());
        await recovered.BasicAckAsync(retained.DeliveryTag, multiple: false, Token);
        await recovered.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: true, Token);
        await recovered.QueueDeleteAsync(deadLetters, ifUnused: false, ifEmpty: true, Token);
    }

    [Fact]
    public async Task NativeSendUsesTheLocalContextWithoutOldRetainedVendorState()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await ChannelAsync(connection);
        string queue = await QueueAsync(channel);
        Activity? sent = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "RabbitMQ.Client.Publisher",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => sent = activity,
        };
        ActivitySource.AddActivityListener(listener);
        using var local = new Activity("publication").SetIdFormat(ActivityIdFormat.W3C).Start();
        var outgoing = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(Guid.NewGuid(), 3),
            new(),
            traceParent: "00-12345678901234567890123456789012-1234567890123456-01",
            traceState: "proof=old"
        );
        await new RabbitMqExportPublisher(channel, queue).PublishAsync(outgoing, Token);
        var parsed = RabbitMqRenderReceiver.Parse(await DeliveryAsync(channel, queue));
        Assert.NotNull(sent);
        Assert.Equal(local.TraceId, sent.TraceId);
        Assert.Equal(local.SpanId, sent.ParentSpanId);
        Assert.True(
            ActivityContext.TryParse(parsed.TraceParent, parsed.TraceState, out var received)
        );
        Assert.Equal(sent.TraceId, received.TraceId);
        Assert.Equal(sent.SpanId, received.SpanId);
        Assert.Null(parsed.TraceState);
        Assert.Equal("proof=old", outgoing.TraceState);
        Assert.Equal(outgoing.MessageId, parsed.MessageId);
    }

    private const string NativeParent = "00-12345678901234567890123456789012-1234567890123456-01";

    [Theory]
    [InlineData("non-text")]
    [InlineData("nul-in-parent")]
    [InlineData("malformed-parent")]
    [InlineData("nul-in-state")]
    public async Task MalformedDiagnosticHeadersDoNotRejectValidNativeDelivery(string defect)
    {
        (object Parent, object State, string? Retained) headers = defect switch
        {
            "non-text" => (42, false, null),
            "nul-in-parent" => (NativeParent.Replace('-', '\0'), "proof=x", null),
            "malformed-parent" => ("not-a-parent", "proof=x", null),
            _ => (NativeParent, "proof=\0"u8.ToArray(), NativeParent),
        };
        string receiver = await ReceiverAsync();
        await using var connection = await ConnectAsync();
        await using var channel = await ChannelAsync(connection);
        string queue = await QueueAsync(channel);
        Guid export = Guid.NewGuid();
        var properties = new BasicProperties
        {
            MessageId = Guid.NewGuid().ToString(),
            Type = "exports.render",
            Headers = new Dictionary<string, object?>
            {
                ["producer-module"] = "exports",
                ["schema-version"] = 1,
                ["traceparent"] = headers.Parent,
                ["tracestate"] = headers.State,
            },
        };
        await channel.BasicPublishAsync(
            "",
            queue,
            true,
            properties,
            JsonSerializer.SerializeToUtf8Bytes(new RenderExportV1(export, 3)),
            Token
        );
        var delivery = await DeliveryAsync(channel, queue);
        var services = new ServiceCollection();
        InboxTestHost.Register(services, receiver);
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await new RabbitMqRenderReceiver(
                channel,
                provider.GetRequiredService<IServiceScopeFactory>()
            ).ReceiveAsync(delivery, Token)
        );
        await using (var retained = DeliveryRows.Create(receiver))
        {
            var row = await retained.Set<InboxRow>().SingleAsync(Token);
            Assert.Equal(headers.Retained, row.TraceParent);
            Assert.Null(row.TraceState);
        }
        var parsed = RabbitMqRenderReceiver.Parse(delivery);
        Assert.Equal(headers.Retained, parsed.TraceParent);
        Assert.Null(parsed.TraceState);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var read = RenderDbContext.Create(receiver);
        Assert.Equal(export, (await read.Set<RenderJob>().SingleAsync(Token)).ExportRequestId);
    }

    [Fact]
    public async Task ExecutableRoundTripUsesIndependentDatabasesAndNoReceiverOutbox()
    {
        string sender = await postgres.CreateDatabaseAsync(Token);
        string receiver = await postgres.CreateDatabaseAsync(Token);
        using var output = new StringWriter();
        await MessagingJourney.RunAsync(
            sender,
            receiver,
            new Uri(rabbit.ConnectionString),
            output,
            Token
        );
        Assert.Contains("local job=Processed", output.ToString());
        await using var exports = ExportDbContext.Create(sender);
        await using var rendering = RenderDbContext.Create(receiver);
        await using var outgoing = DeliveryRows.Create(sender);
        await using var incoming = DeliveryRows.Create(receiver);
        Assert.True((await exports.Set<ExportRequest>().SingleAsync(Token)).Submitted);
        Assert.NotNull((await outgoing.Set<OutboxRow>().SingleAsync(Token)).DispatchedAt);
        Assert.NotNull((await incoming.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        Assert.Equal(3, (await rendering.Set<RenderJob>().SingleAsync(Token)).Pages);
        Assert.Equal(0, await DeliveryRows.InboxTableCountAsync(sender, Token));
        Assert.Equal(0, await DeliveryRows.OutboxTableCountAsync(receiver, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackBeforeAckAndChannelLossAfterCommittedIntakeBothRecoverByNativeRedelivery(
        bool committed
    )
    {
        string receiver = await ReceiverAsync();
        await using var connection = await ConnectAsync();
        await using var channel = await ChannelAsync(connection);
        string queue = await QueueAsync(channel);
        var outgoing = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(Guid.NewGuid(), 3),
            new JsonSerializerOptions(),
            correlationId: "workflow",
            causationId: "parent"
        );
        await new RabbitMqExportPublisher(channel, queue).PublishAsync(outgoing, Token);
        var delivery = await DeliveryAsync(channel, queue);
        var services = new ServiceCollection();
        InboxTestHost.Register(services, receiver);
        services.AddDbContext<RenderDbContext>(options =>
            options.AddInterceptors(new IntakeCommitFault(channel, committed))
        );
        await using (var provider = services.BuildServiceProvider())
            await Assert.ThrowsAnyAsync<Exception>(() =>
                new RabbitMqRenderReceiver(
                    channel,
                    provider.GetRequiredService<IServiceScopeFactory>()
                ).ReceiveAsync(delivery, Token)
            );
        await using (var observer = RenderDbContext.Create(receiver))
        {
            await using var rows = DeliveryRows.Create(receiver);
            Assert.Equal(committed ? 1 : 0, await rows.Set<InboxRow>().CountAsync(Token));
            Assert.Empty(await observer.Set<RenderJob>().ToArrayAsync(Token));
        }
        if (channel.IsOpen)
            await channel.CloseAsync(200, "proof requeue", abort: false, cancellationToken: Token);
        await using var recovered = await ChannelAsync(connection);
        var redelivery = await DeliveryAsync(recovered, queue);
        Assert.True(redelivery.Redelivered);
        Assert.Equal(delivery.BasicProperties.MessageId, redelivery.BasicProperties.MessageId);
        var recoveredServices = new ServiceCollection();
        InboxTestHost.Register(recoveredServices, receiver);
        await using var recovery = recoveredServices.BuildServiceProvider();
        Assert.Equal(
            committed ? InboxReceiveResult.AlreadyReceived : InboxReceiveResult.Queued,
            await new RabbitMqRenderReceiver(
                recovered,
                recovery.GetRequiredService<IServiceScopeFactory>()
            ).ReceiveAsync(redelivery, Token)
        );
        Assert.Null(await recovered.BasicGetAsync(queue, autoAck: false, Token));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(recovery));
        await using var fresh = RenderDbContext.Create(receiver);
        await using var stored = DeliveryRows.Create(receiver);
        Assert.Single(await fresh.Set<RenderJob>().ToArrayAsync(Token));
        var row = await stored.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal("workflow", row.CorrelationId);
        Assert.Equal("parent", row.CausationId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SenderCompletionFailureRepeatsDeliveryButCompletedInboxDoesNotRepeatBusinessWork(
        int schema
    )
    {
        string sender = await postgres.CreateDatabaseAsync(Token);
        string receiver = await ReceiverAsync();
        await using (var database = ExportDbContext.Create(sender))
        {
            await database.Database.MigrateAsync(Token);
            Guid id = Guid.NewGuid();
            database.Add(ExportRequest.Create(id, 3));
            await database.SaveChangesAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                ExportSubmissionResult.Accepted,
                await new ExportRequestCommands(
                    database,
                    new PostgresOutbox<ExportDbContext>(ExportDbContext.Outbox),
                    renderSchemaVersion: schema
                ).SubmitAsync(id, 1, Token)
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }
        await SqlAsync(
            sender,
            "ALTER TABLE exports.outgoing_work ADD CONSTRAINT proof_completion CHECK (dispatched_at IS NULL)"
        );
        await using var connection = await ConnectAsync();
        await using var channel = await ChannelAsync(connection);
        string queue = await QueueAsync(channel);
        var services = new ServiceCollection();
        InboxTestHost.Register(services, receiver);
        await using var provider = services.BuildServiceProvider();
        OutboxCompletionException failure;
        await using (var database = ExportDbContext.Create(sender))
            failure = await Assert.ThrowsAsync<OutboxCompletionException>(() =>
                Dispatcher(database, channel, queue).DispatchNextAsync(database, Token)
            );

        var completionError = Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(PostgresErrorCodes.CheckViolation, completionError.SqlState);
        Assert.Equal("proof_completion", completionError.ConstraintName);
        var first = await DeliveryAsync(channel, queue);
        Assert.Equal(failure.MessageId.ToString(), first.BasicProperties.MessageId);
        var firstEnvelope = RabbitMqRenderReceiver.Parse(first);
        Assert.Equal(schema, firstEnvelope.SchemaVersion);
        var intake = new RabbitMqRenderReceiver(
            channel,
            provider.GetRequiredService<IServiceScopeFactory>()
        );
        Assert.Equal(InboxReceiveResult.Queued, await intake.ReceiveAsync(first, Token));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await SqlAsync(
            sender,
            "ALTER TABLE exports.outgoing_work DROP CONSTRAINT proof_completion; UPDATE exports.outgoing_work SET lease_until = clock_timestamp() - interval '1 second'"
        );
        await using (var fresh = ExportDbContext.Create(sender))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(fresh, channel, queue).DispatchNextAsync(fresh, Token)
            );
        var second = await DeliveryAsync(channel, queue);
        Assert.Equal(first.BasicProperties.MessageId, second.BasicProperties.MessageId);
        var secondEnvelope = RabbitMqRenderReceiver.Parse(second);
        Assert.Equal(schema, secondEnvelope.SchemaVersion);
        Assert.True(JsonElement.DeepEquals(firstEnvelope.Payload, secondEnvelope.Payload));
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await intake.ReceiveAsync(second, Token));
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
        await using var read = RenderDbContext.Create(receiver);
        await using var incoming = DeliveryRows.Create(receiver);
        Assert.Single(await read.Set<RenderJob>().ToArrayAsync(Token));
        Assert.Single(await incoming.Set<InboxRow>().ToArrayAsync(Token));
        await using var senderRead = DeliveryRows.Create(sender);
        var retained = await senderRead.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal(schema, retained.SchemaVersion);
        Assert.True(JsonElement.DeepEquals(firstEnvelope.Payload, retained.Payload));
    }

    [Fact]
    public async Task AcknowledgedIntakeRetainsFailedHandlerWorkAndFreshProcessingNeedsNoBrokerRedelivery()
    {
        string receiver = await ReceiverAsync();
        await SqlAsync(
            receiver,
            "ALTER TABLE rendering.jobs ADD CONSTRAINT proof_render CHECK (\"Pages\" > 3)"
        );
        await using var connection = await ConnectAsync();
        await using var channel = await ChannelAsync(connection);
        string queue = await QueueAsync(channel);
        await new RabbitMqExportPublisher(channel, queue).PublishAsync(
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                "exports.render",
                "exports.render",
                1,
                new RenderExportV1(Guid.NewGuid(), 3),
                new JsonSerializerOptions()
            ),
            Token
        );
        var services = new ServiceCollection();
        InboxTestHost.Register(services, receiver);
        services.AddPostgresInboxDeadLetters<RenderDbContext>(RenderDbContext.Inbox);
        await using var provider = services.BuildServiceProvider();
        await new RabbitMqRenderReceiver(
            channel,
            provider.GetRequiredService<IServiceScopeFactory>()
        ).ReceiveAsync(await DeliveryAsync(channel, queue), Token);
        Assert.Null(await channel.BasicGetAsync(queue, autoAck: false, Token));
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        await using (var observer = RenderDbContext.Create(receiver))
        {
            await using var rows = DeliveryRows.Create(receiver);
            Assert.Empty(await observer.Set<RenderJob>().ToArrayAsync(Token));
            Assert.Null((await rows.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        }
        await SqlAsync(receiver, "ALTER TABLE rendering.jobs DROP CONSTRAINT proof_render");
        await using (var recoveryScope = provider.CreateAsyncScope())
        {
            await using var observer = DeliveryRows.Create(receiver);
            var stopped = await observer.Set<InboxRow>().SingleAsync(Token);
            Assert.NotNull(stopped.DeadLetteredAt);
            Assert.Equal(1, stopped.FailureCount);
            // This trusted fixture acts as operator; HTTP authorization is exercised separately.
            Assert.Equal(
                InboxRetryResult.Retried,
                await recoveryScope
                    .ServiceProvider.InboxDeadLetters<RenderDbContext>()
                    .RetryAsync(
                        stopped.SubscriptionKey,
                        stopped.ProducerKey,
                        stopped.MessageId,
                        stopped.ReceiptId,
                        stopped.Revision,
                        Token
                    )
            );
        }

        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        Assert.Null(await channel.BasicGetAsync(queue, autoAck: false, Token));
        await using var read = RenderDbContext.Create(receiver);
        Assert.Single(await read.Set<RenderJob>().ToArrayAsync(Token));
    }

    private async Task<string> ReceiverAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = RenderDbContext.Create(connection);
        await database.Database.MigrateAsync(Token);
        return connection;
    }

    private Task<IConnection> ConnectAsync() =>
        new ConnectionFactory
        {
            Uri = new Uri(rabbit.ConnectionString),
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

    private static async Task<string> QueueAsync(
        IChannel channel,
        IDictionary<string, object?>? arguments = null
    )
    {
        string queue = "exports.proof." + Guid.NewGuid().ToString("N");
        await channel.QueueDeclareAsync(
            queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: arguments,
            cancellationToken: Token
        );
        return queue;
    }

    private static async Task<BasicGetResult> DeliveryAsync(IChannel channel, string queue)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var delivery = await channel.BasicGetAsync(queue, autoAck: false, timeout.Token);
            if (delivery is not null)
                return delivery;
            await Task.Delay(10, timeout.Token);
        }
    }

    private static IOutboxDispatcher<ExportDbContext> Dispatcher(
        ExportDbContext context,
        IChannel channel,
        string queue
    )
    {
        using var services = new ServiceCollection()
            .AddSingleton(context)
            .AddSingleton(new RabbitMqExportPublisher(channel, queue))
            .AddPostgresOutboxDispatcher<ExportDbContext, RabbitMqExportPublisher>(
                ExportDbContext.Outbox,
                new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1))
            )
            .BuildServiceProvider();
        return services.GetRequiredService<IOutboxDispatcher<ExportDbContext>>();
    }

    private sealed class IntakeCommitFault(IChannel channel, bool afterCommit)
        : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (!afterCommit)
                throw new IOException("intake transaction failed before commit");
            return ValueTask.FromResult(result);
        }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (afterCommit)
                await channel.CloseAsync(
                    200,
                    "committed intake before ack",
                    abort: false,
                    cancellationToken: cancellationToken
                );
        }
    }
}
