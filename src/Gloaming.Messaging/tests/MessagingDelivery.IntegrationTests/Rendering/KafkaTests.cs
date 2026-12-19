using System.Data.Common;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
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
using static Gloaming.Messaging.Delivery.IntegrationTests.Rendering.RenderingSteps;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

[Collection("Rendering")]
public sealed class KafkaTests(PostgreSqlFixture postgres, KafkaFixture kafka)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutboxDispatchReachesTheInboxAndTheGroupAdvancesOnlyAfterCommittedIntake()
    {
        string sender = await postgres.CreateDatabaseAsync(Token);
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
                    new PostgresOutbox<ExportDbContext>(ExportDbContext.Outbox)
                ).SubmitAsync(id, 1, Token)
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        string topic = await kafka.TopicAsync();
        using (var producer = Producer())
        await using (var database = ExportDbContext.Create(sender))
            Assert.Equal(
                OutboxDispatchResult.Published,
                await Dispatcher(database, new KafkaExportPublisher(producer, topic))
                    .DispatchNextAsync(database, Token)
            );

        string receiver = await ReceiverAsync();
        await using var provider = Rendering(receiver);
        using var consumer = KafkaRenderReceiver.CreateConsumer(
            kafka.Consumer(Guid.NewGuid().ToString()),
            topic
        );
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var loop = Task.Run(
            () =>
                new KafkaRenderReceiver(
                    consumer,
                    provider.GetRequiredService<IServiceScopeFactory>()
                ).RunAsync(stop.Token),
            Token
        );
        try
        {
            await using var observer = DeliveryRows.Create(receiver);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (!loop.IsCompleted && !await observer.Set<InboxRow>().AnyAsync(timeout.Token))
                await Task.Delay(50, timeout.Token);
        }
        finally
        {
            // Stop the loop on every exit and wait until its Consume returns, so the consumer is
            // never closed or disposed while the loop still uses it.
            await stop.CancelAsync();
            await loop.ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing
                    | ConfigureAwaitOptions.ContinueOnCapturedContext
            );
        }

        // Cancellation reaches the loop only at its next Consume, after the position commit. A
        // loop that ended with its own error fails here with that error.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.Equal(new Offset(1), Committed(consumer, topic));
        consumer.Close();

        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var exports = DeliveryRows.Create(sender);
        await using var rendering = RenderDbContext.Create(receiver);
        await using var retained = DeliveryRows.Create(receiver);
        var outgoing = await exports.Set<OutboxRow>().SingleAsync(Token);
        Assert.NotNull(outgoing.DispatchedAt);
        var incoming = await retained.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(outgoing.MessageId, incoming.MessageId);
        Assert.NotNull(incoming.ProcessedAt);
        Assert.Equal(3, (await rendering.Set<RenderJob>().SingleAsync(Token)).Pages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashBeforeThePositionCommitDeliversAgainAndTheInboxDeduplicates(
        bool committed
    )
    {
        string receiver = await ReceiverAsync();
        string topic = await kafka.TopicAsync();
        var outgoing = Render(correlationId: "workflow", causationId: "parent");
        using (var producer = Producer())
            await new KafkaExportPublisher(producer, topic).PublishAsync(outgoing, Token);
        string group = Guid.NewGuid().ToString();
        var config = kafka.Consumer(group);

        ConsumeResult<byte[], byte[]> first;
        var crashed = KafkaRenderReceiver.CreateConsumer(config, topic);
        try
        {
            first = Next(crashed);
            var services = new ServiceCollection();
            RenderServices.AddRendering(services, receiver);
            services.AddDbContext<RenderDbContext>(options =>
                options.AddInterceptors(new IntakeCommitFault(committed))
            );
            await using var provider = services.BuildServiceProvider();
            await Assert.ThrowsAsync<IOException>(() =>
                new KafkaRenderReceiver(
                    crashed,
                    provider.GetRequiredService<IServiceScopeFactory>()
                ).ReceiveAsync(first, Token)
            );
            Assert.Equal(Offset.Unset, Committed(crashed, topic));
        }
        finally
        {
            // Dispose without Close: no position commit and no group leave, as after process
            // loss. The group reassigns the partition when the member's session expires.
            crashed.Dispose();
        }

        await using (var observer = RenderDbContext.Create(receiver))
        {
            await using var rows = DeliveryRows.Create(receiver);
            Assert.Equal(committed ? 1 : 0, await rows.Set<InboxRow>().CountAsync(Token));
            Assert.Empty(await observer.Set<RenderJob>().ToArrayAsync(Token));
        }

        await using var recovery = Rendering(receiver);
        using (var restarted = KafkaRenderReceiver.CreateConsumer(config, topic))
        {
            var redelivery = Next(restarted);
            Assert.Equal(first.Offset, redelivery.Offset);
            Assert.Equal(outgoing.MessageId, KafkaRenderReceiver.Parse(redelivery).MessageId);
            Assert.Equal(
                committed ? InboxReceiveResult.AlreadyReceived : InboxReceiveResult.Queued,
                await new KafkaRenderReceiver(
                    restarted,
                    recovery.GetRequiredService<IServiceScopeFactory>()
                ).ReceiveAsync(redelivery, Token)
            );
            Assert.Equal(new Offset(1), Committed(restarted, topic));
            restarted.Close();
        }

        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(recovery));
        await using var fresh = RenderDbContext.Create(receiver);
        await using var stored = DeliveryRows.Create(receiver);
        Assert.Single(await fresh.Set<RenderJob>().ToArrayAsync(Token));
        var row = await stored.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(outgoing.MessageId, row.MessageId);
        Assert.Equal("workflow", row.CorrelationId);
        Assert.Equal("parent", row.CausationId);
    }

    [Fact]
    public async Task PublicationReturnsOnlyWhenKafkaReportsTheRecordPersisted()
    {
        string topic = await kafka.TopicAsync();
        var outgoing = Render(
            correlationId: "workflow",
            causationId: "parent",
            traceParent: "00-12345678901234567890123456789012-1234567890123456-01",
            traceState: "proof=retained"
        );
        using (var producer = Producer())
            await new KafkaExportPublisher(producer, topic).PublishAsync(outgoing, Token);

        // Without acknowledgements Kafka can only report the record as possibly persisted, so
        // the publisher fails and the outbox would retry, although the broker stored it.
        using (
            var unacknowledged = new ProducerBuilder<byte[], byte[]>(
                new ProducerConfig { BootstrapServers = kafka.BootstrapServers, Acks = Acks.None }
            ).Build()
        )
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new KafkaExportPublisher(unacknowledged, topic).PublishAsync(outgoing, Token)
            );
            Assert.Equal(
                "Kafka reported PossiblyPersisted for the export record, not Persisted.",
                failure.Message
            );
        }

        using var consumer = KafkaRenderReceiver.CreateConsumer(
            kafka.Consumer(Guid.NewGuid().ToString()),
            topic
        );
        var parsed = KafkaRenderReceiver.Parse(Next(consumer));
        Assert.Equal(outgoing.MessageId, parsed.MessageId);
        Assert.Equal("exports", parsed.ProducerKey);
        Assert.Equal(outgoing.MessageName, parsed.MessageName);
        Assert.Equal(outgoing.SchemaVersion, parsed.SchemaVersion);
        Assert.True(JsonElement.DeepEquals(outgoing.Payload, parsed.Payload));
        Assert.Null(parsed.TenantKey);
        Assert.Equal("workflow", parsed.CorrelationId);
        Assert.Equal("parent", parsed.CausationId);
        Assert.Equal(outgoing.TraceParent, parsed.TraceParent);
        Assert.Equal(outgoing.TraceState, parsed.TraceState);
        Assert.Equal(outgoing.MessageId, KafkaRenderReceiver.Parse(Next(consumer)).MessageId);
        consumer.Close();
    }

    [Fact]
    public async Task InadmissibleRecordStopsIntakeWithoutCommittingItsPosition()
    {
        string receiver = await ReceiverAsync();
        string topic = await kafka.TopicAsync();
        using (var producer = Producer())
        {
            var foreign = Record(Render());
            Replace(foreign.Headers, "producer-module", Encoding.UTF8.GetBytes("billing"));
            await producer.ProduceAsync(topic, foreign, Token);
            await new KafkaExportPublisher(producer, topic).PublishAsync(Render(), Token);
        }

        string group = Guid.NewGuid().ToString();
        await using var provider = Rendering(receiver);
        using (var consumer = KafkaRenderReceiver.CreateConsumer(kafka.Consumer(group), topic))
        {
            var intake = new KafkaRenderReceiver(
                consumer,
                provider.GetRequiredService<IServiceScopeFactory>()
            );
            // Bounded, so a loop that skips the record and waits for more work fails the proof.
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
            bounded.CancelAfter(TimeSpan.FromSeconds(30));
            await Assert.ThrowsAsync<InvalidDataException>(() => intake.RunAsync(bounded.Token));
            Assert.Equal(Offset.Unset, Committed(consumer, topic));
            consumer.Close();
        }

        await using (var observer = DeliveryRows.Create(receiver))
            Assert.Empty(await observer.Set<InboxRow>().ToArrayAsync(Token));

        // The later valid record waits behind the inadmissible one until the deployment acts.
        using var restarted = KafkaRenderReceiver.CreateConsumer(kafka.Consumer(group), topic);
        Assert.Equal(new Offset(0), Next(restarted).Offset);
        restarted.Close();
    }

    [Theory]
    [InlineData(AutoOffsetReset.Earliest, true)]
    [InlineData(null, false)]
    public async Task WithoutACommittedPositionOnlyAReplayingResetPolicyRedeliversAFailedRecord(
        AutoOffsetReset? reset,
        bool replays
    )
    {
        string receiver = await ReceiverAsync();
        string topic = await kafka.TopicAsync();
        using var producer = Producer();
        var foreign = Record(Render());
        Replace(foreign.Headers, "producer-module", Encoding.UTF8.GetBytes("billing"));
        await producer.ProduceAsync(topic, foreign, Token);

        string group = Guid.NewGuid().ToString();
        await using var provider = Rendering(receiver);
        using (var consumer = KafkaRenderReceiver.CreateConsumer(kafka.Consumer(group), topic))
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
            bounded.CancelAfter(TimeSpan.FromSeconds(30));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new KafkaRenderReceiver(
                    consumer,
                    provider.GetRequiredService<IServiceScopeFactory>()
                ).RunAsync(bounded.Token)
            );
            Assert.Equal(Offset.Unset, Committed(consumer, topic));
            consumer.Close();
        }

        // The group has no committed position, so the restarted member's reset policy decides
        // where it starts. Latest starts at the end of the partition whenever the member resets,
        // so publish until a record arrives.
        var config = kafka.Consumer(group);
        config.AutoOffsetReset = reset;
        using var restarted = KafkaRenderReceiver.CreateConsumer(config, topic);
        var publisher = new KafkaExportPublisher(producer, topic);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        ConsumeResult<byte[], byte[]>? next = null;
        while (next is null)
        {
            await publisher.PublishAsync(Render(), timeout.Token);
            next = restarted.Consume(TimeSpan.FromSeconds(1));
        }

        if (replays)
            Assert.Equal(new Offset(0), next.Offset);
        else
            Assert.True(next.Offset > new Offset(0), $"Restarted at offset {next.Offset}.");

        restarted.Close();
    }

    public static TheoryData<string> Defects =>
        [
            "missing-id",
            "repeated-id",
            "foreign-producer",
            "non-text-producer",
            "signed-schema",
            "tombstone",
            "malformed-json",
            "unsupported-schema",
        ];

    [Theory]
    [MemberData(nameof(Defects))]
    public void AdmissionRejectsInvalidTransportMetadataAndPayloadPermanently(string defect)
    {
        var record = Delivered(Record(Render()));
        var headers = record.Message.Headers;
        switch (defect)
        {
            case "missing-id":
                headers.Remove("message-id");
                break;
            case "repeated-id":
                headers.Add("message-id", Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()));
                break;
            case "foreign-producer":
                Replace(headers, "producer-module", Encoding.UTF8.GetBytes("billing"));
                break;
            case "non-text-producer":
                Replace(headers, "producer-module", [0x65, 0xFF]);
                break;
            case "signed-schema":
                Replace(headers, "schema-version", Encoding.UTF8.GetBytes("+1"));
                break;
            case "tombstone":
                record.Message.Value = null!;
                break;
            case "malformed-json":
                record.Message.Value = Encoding.UTF8.GetBytes("{not json");
                break;
            default:
                Replace(headers, "schema-version", Encoding.UTF8.GetBytes("3"));
                break;
        }

        Assert.Throws<InvalidDataException>(() => KafkaRenderReceiver.Parse(record));
    }

    [Theory]
    [InlineData("malformed-parent")]
    [InlineData("non-text-state")]
    public void MalformedDiagnosticHeadersDoNotRejectAnOtherwiseValidRecord(string defect)
    {
        var outgoing = Render(
            traceParent: "00-12345678901234567890123456789012-1234567890123456-01",
            traceState: "proof=x"
        );
        var record = Delivered(Record(outgoing));
        if (defect == "malformed-parent")
            Replace(record.Message.Headers, "traceparent", Encoding.UTF8.GetBytes("not-a-parent"));
        else
            Replace(record.Message.Headers, "tracestate", [0x70, 0xFF]);

        Assert.Equal(outgoing.MessageId, KafkaRenderReceiver.Parse(record).MessageId);
    }

    private static OutgoingMessage Render(
        string? correlationId = null,
        string? causationId = null,
        string? traceParent = null,
        string? traceState = null
    ) =>
        OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(Guid.NewGuid(), 3),
            new JsonSerializerOptions(),
            correlationId: correlationId,
            causationId: causationId,
            traceParent: traceParent,
            traceState: traceState
        );

    // The literal wire contract: metadata in headers, the payload as the record value.
    private static Message<byte[], byte[]> Record(OutgoingMessage message)
    {
        var headers = new Headers
        {
            { "message-id", Encoding.UTF8.GetBytes(message.MessageId.ToString()) },
            { "message-name", Encoding.UTF8.GetBytes(message.MessageName) },
            { "producer-module", Encoding.UTF8.GetBytes("exports") },
            { "schema-version", Encoding.UTF8.GetBytes("1") },
        };
        if (message.TraceParent is not null)
            headers.Add("traceparent", Encoding.UTF8.GetBytes(message.TraceParent));
        if (message.TraceState is not null)
            headers.Add("tracestate", Encoding.UTF8.GetBytes(message.TraceState));
        return new Message<byte[], byte[]>
        {
            Key = Encoding.UTF8.GetBytes(message.MessageId.ToString()),
            Value = Encoding.UTF8.GetBytes(message.Payload.GetRawText()),
            Headers = headers,
        };
    }

    private static ConsumeResult<byte[], byte[]> Delivered(Message<byte[], byte[]> message) =>
        new() { Message = message };

    private static void Replace(Headers headers, string key, byte[] value)
    {
        headers.Remove(key);
        headers.Add(key, value);
    }

    private IProducer<byte[], byte[]> Producer() =>
        KafkaExportPublisher.CreateProducer(
            new ProducerConfig { BootstrapServers = kafka.BootstrapServers }
        );

    private static ConsumeResult<byte[], byte[]> Next(IConsumer<byte[], byte[]> consumer)
    {
        // Joining the group, and after a crash waiting for the old member's session to expire,
        // takes seconds; Consume blocks until a record is fetched, so bound that wait.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return consumer.Consume(timeout.Token);
    }

    private static Offset Committed(IConsumer<byte[], byte[]> consumer, string topic) =>
        consumer
            .Committed([new TopicPartition(topic, 0)], TimeSpan.FromSeconds(10))
            .Single()
            .Offset;

    private async Task<string> ReceiverAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = RenderDbContext.Create(connection);
        await database.Database.MigrateAsync(Token);
        return connection;
    }

    private static ServiceProvider Rendering(string connection)
    {
        var services = new ServiceCollection();
        RenderServices.AddRendering(services, connection);
        return services.BuildServiceProvider();
    }

    private static IOutboxDispatcher<ExportDbContext> Dispatcher(
        ExportDbContext context,
        KafkaExportPublisher publisher
    )
    {
        using var services = new ServiceCollection()
            .AddSingleton(context)
            .AddSingleton(publisher)
            .AddPostgresOutboxDispatcher<ExportDbContext, KafkaExportPublisher>(
                ExportDbContext.Outbox,
                new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1))
            )
            .BuildServiceProvider();
        return services.GetRequiredService<IOutboxDispatcher<ExportDbContext>>();
    }

    private sealed class IntakeCommitFault(bool afterCommit) : DbTransactionInterceptor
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

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) =>
            afterCommit
                ? throw new IOException("process lost after committed intake")
                : Task.CompletedTask;
    }
}
