using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.Messaging.Delivery.IntegrationTests.Rendering.RenderingSteps;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

[Collection("Rendering")]
public sealed class SchemaCompatibilityTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string V2 = """
        {"ExportRequestId":"5fb412d3-828b-42ca-8f43-ed760517d213","PageCount":3}
        """;
    private const string V1 = """
        {"ExportRequestId":"5fb412d3-828b-42ca-8f43-ed760517d213","Pages":3}
        """;

    [Fact]
    public async Task FutureSchemaDelivery_AfterARedrive_IsDeadLetteredAgainWithItsEnvelopeUnchanged()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var setup = RenderDbContext.Create(connection))
            await setup.Database.MigrateAsync(Token);

        var outgoing = Message(Guid.NewGuid(), 3, V2);
        var incoming = new IncomingMessage(
            outgoing.MessageId,
            "exports",
            outgoing.MessageName,
            3,
            outgoing.Payload,
            correlationId: outgoing.CorrelationId,
            causationId: outgoing.CausationId
        );
        await using var reader = Reader(connection, legacy: false);
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(reader, incoming));
        for (int cycle = 0; cycle < 2; cycle++)
        {
            Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(reader));
            await using var scope = reader.CreateAsyncScope();
            var letters = scope.ServiceProvider.InboxDeadLetters<RenderDbContext>();
            var stopped = await letters.GetAsync(
                RenderExportHandler.Subscription,
                "exports",
                incoming.MessageId,
                Token
            );
            Assert.NotNull(stopped);
            Assert.Equal(cycle + 1, stopped.FailureCount);
            Assert.Equal("render-command-conflict", stopped.LastFailureCode);
            if (cycle == 0)
                Assert.Equal(
                    DeadLetterRedriveResult.Redriven,
                    await RedriveAsync(
                        reader,
                        incoming.MessageId,
                        stopped.ReceiptId,
                        stopped.Revision
                    )
                );
        }

        await using var read = RenderDbContext.Create(connection);
        await using var rows = DeliveryRows.Create(connection);
        Assert.Empty(await read.Set<RenderJob>().ToArrayAsync(Token));
        var retained = await rows.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(incoming.MessageId, retained.MessageId);
        Assert.Equal(3, retained.SchemaVersion);
        Assert.True(JsonElement.DeepEquals(incoming.Payload, retained.Payload));
        Assert.NotNull(retained.DeadLetteredAt);
        Assert.Equal(1, retained.RedriveCount);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task RetainedDelivery_AcrossAReaderUpgrade_ProducesOneJobAndKeepsItsEnvelope(
        int schema,
        bool runLegacyProcessor
    )
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var setup = RenderDbContext.Create(connection))
            await setup.Database.MigrateAsync(Token);

        var outgoing = Message(Guid.NewGuid(), schema, schema == 1 ? V1 : V2);
        var incoming = new IncomingMessage(
            outgoing.MessageId,
            "exports",
            outgoing.MessageName,
            schema,
            outgoing.Payload,
            correlationId: outgoing.CorrelationId,
            causationId: outgoing.CausationId
        );
        await using (var legacy = Reader(connection, legacy: true))
        {
            // Privileged fixture intake models an old processor seeing work already retained by new intake.
            Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(legacy, incoming));
            if (runLegacyProcessor)
            {
                if (schema == 1)
                    Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(legacy));
                else
                    Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(legacy));
            }

            await using var read = RenderDbContext.Create(connection);
            Assert.Equal(
                schema == 1 && runLegacyProcessor ? 1 : 0,
                await read.Set<RenderJob>().CountAsync(Token)
            );
        }

        await using var upgraded = Reader(connection, legacy: false);
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(upgraded, incoming));
        if (schema == 2)
        {
            await using var scope = upgraded.CreateAsyncScope();
            var letters = scope.ServiceProvider.InboxDeadLetters<RenderDbContext>();
            var stopped = await letters.GetAsync(
                RenderExportHandler.Subscription,
                "exports",
                incoming.MessageId,
                Token
            );
            Assert.NotNull(stopped);
            Assert.Equal(1, stopped.FailureCount);
            Assert.Equal("render-command-conflict", stopped.LastFailureCode);
            var competing = await Task.WhenAll(
                RedriveAsync(upgraded, incoming.MessageId, stopped.ReceiptId, stopped.Revision),
                RedriveAsync(upgraded, incoming.MessageId, stopped.ReceiptId, stopped.Revision)
            );
            Assert.Single(competing, result => result == DeadLetterRedriveResult.Redriven);
            Assert.Single(competing, result => result == DeadLetterRedriveResult.NotApplied);
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await RedriveAsync(
                    upgraded,
                    incoming.MessageId,
                    stopped.ReceiptId,
                    stopped.Revision
                )
            );
        }

        Assert.Equal(
            schema == 1 && runLegacyProcessor
                ? InboxProcessingResult.NoWork
                : InboxProcessingResult.Processed,
            await ProcessAsync(upgraded)
        );
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(upgraded, incoming));
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(upgraded));
        await using var fresh = RenderDbContext.Create(connection);
        await using var rows = DeliveryRows.Create(connection);
        Assert.Equal(3, (await fresh.Set<RenderJob>().SingleAsync(Token)).Pages);
        var retained = await rows.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(incoming.MessageId, retained.MessageId);
        Assert.Equal(schema, retained.SchemaVersion);
        Assert.True(JsonElement.DeepEquals(incoming.Payload, retained.Payload));
        Assert.Equal("compatibility", retained.CorrelationId);
        Assert.Equal("original-command", retained.CausationId);
        Assert.NotNull(retained.ProcessedAt);
        Assert.Equal(schema == 2 ? 1 : 0, retained.FailureCount);
        Assert.Equal(schema == 2 ? 1 : 0, retained.RedriveCount);
    }

    [Fact]
    public async Task ExportDeliveries_InBothSchemaVersions_KeepOneReceiptPerIdAndProduceOneJob()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var setup = RenderDbContext.Create(connection))
            await setup.Database.MigrateAsync(Token);

        await using var reader = Reader(connection, legacy: false);
        Guid id = Guid.NewGuid();
        var original = Incoming(id, 1, V1);
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(reader, original));
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(reader, original));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(reader));
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(reader, original));
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(reader));
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveAsync(reader, Incoming(id, 2, V2))
        );

        Assert.Equal(
            InboxReceiveResult.Queued,
            await ReceiveAsync(reader, Incoming(Guid.NewGuid(), 2, V2))
        );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(reader));
        await using var read = RenderDbContext.Create(connection);
        await using var stored = DeliveryRows.Create(connection);
        Assert.Single(await read.Set<RenderJob>().ToArrayAsync(Token));
        var rows = await stored
            .Set<InboxRow>()
            .OrderBy(row => row.SchemaVersion)
            .ToArrayAsync(Token);
        Assert.Equal(2, rows.Length);
        Assert.Equal(1, rows[0].SchemaVersion);
        Assert.Equal(2, rows[1].SchemaVersion);
        using var expectedV1 = JsonDocument.Parse(V1);
        using var expectedV2 = JsonDocument.Parse(V2);
        Assert.True(JsonElement.DeepEquals(expectedV1.RootElement, rows[0].Payload));
        Assert.True(JsonElement.DeepEquals(expectedV2.RootElement, rows[1].Payload));
    }

    [Fact]
    public async Task SchemaTwoDelivery_OnProcessing_IsAppliedWithoutChangingTheRetainedEnvelope()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var setup = RenderDbContext.Create(connection))
            await setup.Database.MigrateAsync(Token);

        await using var reader = Reader(connection, legacy: false);
        Guid id = Guid.NewGuid();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(reader, Incoming(id, 2, V2)));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(reader));
        await using var read = RenderDbContext.Create(connection);
        await using var rows = DeliveryRows.Create(connection);
        var job = await read.Set<RenderJob>().SingleAsync(Token);
        Assert.Equal(Guid.Parse("5fb412d3-828b-42ca-8f43-ed760517d213"), job.ExportRequestId);
        Assert.Equal(3, job.Pages);
        var retained = await rows.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(id, retained.MessageId);
        Assert.Equal(2, retained.SchemaVersion);
        Assert.Equal("compatibility", retained.CorrelationId);
        Assert.Equal("original-command", retained.CausationId);
        using var expected = JsonDocument.Parse(V2);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, retained.Payload));
        Assert.NotNull(retained.ProcessedAt);
    }

    private static IncomingMessage Incoming(Guid id, int schema, string json)
    {
        var outgoing = Message(id, schema, json);
        return new(
            outgoing.MessageId,
            "exports",
            outgoing.MessageName,
            schema,
            outgoing.Payload,
            correlationId: outgoing.CorrelationId,
            causationId: outgoing.CausationId
        );
    }

    private static OutgoingMessage Message(Guid id, int schema, string json)
    {
        using var payload = JsonDocument.Parse(json);
        return new(
            id,
            "exports.render",
            "exports.render",
            schema,
            payload.RootElement,
            correlationId: "compatibility",
            causationId: "original-command"
        );
    }

    private static ServiceProvider Reader(string connection, bool legacy)
    {
        var services = new ServiceCollection();
        if (legacy)
        {
            services.AddLogging();
            services.AddDbContext<RenderDbContext>(options =>
                RenderDbContext.Configure(options, connection)
            );
            services.AddPostgresInbox<RenderDbContext>(RenderDbContext.Inbox);
            services.AddPostgresInboxProcessor<RenderDbContext>(
                RenderDbContext.Inbox,
                TimeSpan.FromSeconds(1)
            );
            services.AddInboxHandler<RenderDbContext, LegacyV1Handler>(
                RenderExportHandler.Subscription
            );
            services.AddInboxFailurePolicy<RenderDbContext, RenderInboxFailurePolicy>();
        }
        else
            RenderServices.AddRendering(services, connection);

        services.AddPostgresInboxDeadLetters<RenderDbContext>(RenderDbContext.Inbox);
        return services.BuildServiceProvider();
    }

    private static async Task<InboxReceiveResult> ReceiveAsync(
        IServiceProvider services,
        IncomingMessage message
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.ReceiveAsync<RenderDbContext>(
            RenderExportHandler.Subscription,
            message,
            Token
        );
    }

    private static async Task<DeadLetterRedriveResult> RedriveAsync(
        IServiceProvider services,
        Guid message,
        Guid receiptId,
        long revision
    )
    {
        await using var scope = services.CreateAsyncScope();
        return await scope
            .ServiceProvider.InboxDeadLetters<RenderDbContext>()
            .RedriveAsync(
                RenderExportHandler.Subscription,
                "exports",
                message,
                receiptId,
                revision,
                Token
            );
    }

    // Frozen behavior of the v1-only consumer at 86331de; this is not a production reader mode.
    public sealed class LegacyV1Handler(RenderDbContext database)
        : EfInboxHandler<RenderDbContext>(database)
    {
        private sealed record LegacyCommand(Guid ExportRequestId, int Pages);

        protected override async Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            if (
                message.ProducerKey != "exports"
                || message.MessageName != "exports.render"
                || message.SchemaVersion != 1
                || message.TenantKey is not null
            )
                throw new InvalidDataException("The v1 fixture cannot interpret this envelope.");

            var command = message.Payload.Deserialize<LegacyCommand>()
                ?? throw new InvalidDataException("A render command is required.");
            if (command.ExportRequestId == Guid.Empty || command.Pages <= 0)
                throw new InvalidDataException(
                    "An export identity and positive pages are required."
                );

            var existing = await Database
                .Set<RenderJob>()
                .SingleOrDefaultAsync(
                    row => row.ExportRequestId == command.ExportRequestId,
                    cancellationToken
                );
            if (existing is null)
                Database.Add(RenderJob.Create(command.ExportRequestId, command.Pages));
            else if (existing.Pages != command.Pages)
                throw new InvalidDataException("The export identity has conflicting requirements.");
        }
    }
}
