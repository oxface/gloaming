using System.Net;
using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

// The in-process Rendering proofs run one at a time. BrokerTests' activity listener records
// every RabbitMQ publication in this process.
[CollectionDefinition("Rendering")]
public sealed class RenderingProofs;

[Collection("Rendering")]
public sealed class AdoptionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExpiredDeliveryIsAcceptedAgainButRenderingRetainsItsIndependentBusinessIdempotency()
    {
        string connection = await DatabaseAsync();
        await using var app = InboxTestHost.Build(connection, "http://127.0.0.1:0");
        await app.StartAsync(Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var publisher = new HttpCommandPublisher(client, Address(app.Services));
        Guid export = Guid.NewGuid();
        var message = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(export, 3),
            new JsonSerializerOptions()
        );
        await publisher.PublishAsync(message, Token);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(app.Services));
        await using var read = RenderDbContext.Create(connection);
        await using var rows = DeliveryRows.Create(connection);
        var original = await rows.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
        await SqlAsync(
            connection,
            "UPDATE rendering.incoming_work SET processed_at = '2020-01-01Z'"
        );
        Assert.Equal(
            1,
            await read.InTransactionAsync(
                transaction =>
                    PostgresInboxRetention.DeleteProcessedBatchAsync(
                        transaction,
                        RenderDbContext.Inbox,
                        RenderExportHandler.Subscription,
                        "exports",
                        new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero),
                        1,
                        Token
                    ),
                Token
            )
        );
        await publisher.PublishAsync(message, Token);
        var recreated = await rows.Set<InboxRow>().AsNoTracking().SingleAsync(Token);
        Assert.Null(recreated.ProcessedAt);
        Assert.NotEqual(original.ReceiptId, recreated.ReceiptId);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(app.Services));
        Assert.Equal(export, (await read.Set<RenderJob>().SingleAsync(Token)).ExportRequestId);
        Assert.Equal(3, (await read.Set<RenderJob>().SingleAsync(Token)).Pages);
        Assert.Equal(1, await rows.Set<InboxRow>().CountAsync(Token));
        await app.StopAsync(Token);
    }

    [Fact]
    public async Task HttpAcceptanceRetainsWorkBeforeProcessingAndConflictingIdentityIsNotAccepted()
    {
        string connection = await DatabaseAsync();
        await using var app = InboxTestHost.Build(connection, "http://127.0.0.1:0");
        await app.StartAsync(Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var publisher = new HttpCommandPublisher(client, Address(app.Services));
        Guid export = Guid.NewGuid();
        var message = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(export, 3),
            new JsonSerializerOptions(),
            correlationId: "conversation",
            causationId: "upstream"
        );
        await publisher.PublishAsync(message, Token);
        await publisher.PublishAsync(message, Token);
        await using (var fresh = RenderDbContext.Create(connection))
        {
            await using var stored = DeliveryRows.Create(connection);
            Assert.Empty(await fresh.Set<RenderJob>().ToArrayAsync(Token));
            var row = Assert.Single(await stored.Set<InboxRow>().ToArrayAsync(Token));
            Assert.Null(row.ProcessedAt);
            Assert.Equal("conversation", row.CorrelationId);
            Assert.Equal("upstream", row.CausationId);
            Assert.Null(row.TenantKey);
            Assert.Equal(0, await DeliveryRows.OutboxTableCountAsync(connection, Token));
            Assert.False(fresh.Database.HasPendingModelChanges());
        }
        var conflict = new OutgoingMessage(
            message.MessageId,
            message.RouteKey,
            message.MessageName,
            1,
            JsonSerializer.SerializeToElement(new RenderExportV1(export, 4)),
            correlationId: "conversation",
            causationId: "upstream"
        );
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            publisher.PublishAsync(conflict, Token)
        );
        Assert.Equal(HttpStatusCode.Conflict, failure.StatusCode);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(app.Services));
        await publisher.PublishAsync(message, Token);
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(app.Services));
        // A new delivery identity does not change the consumer's semantic job identity.
        await publisher.PublishAsync(
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                "exports.render",
                "exports.render",
                1,
                new RenderExportV1(export, 3),
                new JsonSerializerOptions()
            ),
            Token
        );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(app.Services));
        await using var read = RenderDbContext.Create(connection);
        await using var rows = DeliveryRows.Create(connection);
        Assert.Equal(export, (await read.Set<RenderJob>().SingleAsync(Token)).ExportRequestId);
        Assert.Equal(
            2,
            await rows.Set<InboxRow>().CountAsync(row => row.ProcessedAt != null, Token)
        );
        Assert.Null(app.Services.GetService<IMessagePublisher>());
        await using var scope = app.Services.CreateAsyncScope();
        Assert.Null(scope.ServiceProvider.GetService<IOutbox<RenderDbContext>>());
        await app.StopAsync(Token);
    }

    [Fact]
    public async Task IntakeSqlFailureReturnsNoAcceptanceAndFreshRequestCanRecover()
    {
        string connection = await DatabaseAsync();
        await SqlAsync(
            connection,
            "ALTER TABLE rendering.incoming_work ADD CONSTRAINT proof_intake CHECK (schema_version > 1)"
        );
        await using var app = InboxTestHost.Build(connection, "http://127.0.0.1:0");
        await app.StartAsync(Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var publisher = new HttpCommandPublisher(client, Address(app.Services));
        var message = OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            "exports.render",
            "exports.render",
            1,
            new RenderExportV1(Guid.NewGuid(), 3),
            new JsonSerializerOptions()
        );
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            publisher.PublishAsync(message, Token)
        );
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        await using (var observer = DeliveryRows.Create(connection))
            Assert.Empty(await observer.Set<InboxRow>().ToArrayAsync(Token));
        await SqlAsync(
            connection,
            "ALTER TABLE rendering.incoming_work DROP CONSTRAINT proof_intake"
        );
        await publisher.PublishAsync(message, Token);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(app.Services));
        await app.StopAsync(Token);
    }

    [Fact]
    public async Task OptionalWorkerProcessesCommittedIntakeWithoutAnOutboxDependency()
    {
        string connection = await DatabaseAsync();
        await using var app = InboxTestHost.Build(connection, "http://127.0.0.1:0", worker: true);
        await app.StartAsync(Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var publisher = new HttpCommandPublisher(client, Address(app.Services));
        Guid id = Guid.NewGuid();
        await publisher.PublishAsync(
            OutgoingMessage.FromPayload(
                Guid.NewGuid(),
                "exports.render",
                "exports.render",
                1,
                new RenderExportV1(id, 2),
                new JsonSerializerOptions()
            ),
            Token
        );
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var read = RenderDbContext.Create(connection);
            await using var rows = DeliveryRows.Create(connection);
            if (await rows.Set<InboxRow>().AnyAsync(row => row.ProcessedAt != null, timeout.Token))
            {
                Assert.Equal(
                    id,
                    (await read.Set<RenderJob>().SingleAsync(timeout.Token)).ExportRequestId
                );
                break;
            }
            await Task.Delay(10, timeout.Token);
        }
        await app.StopAsync(Token);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "unadmitted-tenant")]
    public async Task InvalidCommandOrTenantMetadataIsRejectedBeforeRetainingWork(
        int pages,
        string? tenant
    )
    {
        string connection = await DatabaseAsync();
        await using var app = InboxTestHost.Build(connection, "http://127.0.0.1:0");
        await app.StartAsync(Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var publisher = new HttpCommandPublisher(client, Address(app.Services));
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            publisher.PublishAsync(
                OutgoingMessage.FromPayload(
                    Guid.NewGuid(),
                    "exports.render",
                    "exports.render",
                    1,
                    new RenderExportV1(Guid.NewGuid(), pages),
                    new JsonSerializerOptions(),
                    tenant
                ),
                Token
            )
        );
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        await using var read = DeliveryRows.Create(connection);
        Assert.Empty(await read.Set<InboxRow>().ToArrayAsync(Token));
        await app.StopAsync(Token);
    }

    private async Task<string> DatabaseAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = RenderDbContext.Create(connection);
        await database.Database.MigrateAsync(Token);
        return connection;
    }

    internal static Uri Address(IServiceProvider services) =>
        new(
            new Uri(
                services
                    .GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!
                    .Addresses.Single()
            ),
            "/commands"
        );

    internal static async Task<InboxProcessingResult> ProcessAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessNextAsync<RenderDbContext>(
            RenderExportHandler.Subscription,
            Token
        );
    }

    internal static async Task SqlAsync(string connection, string sql)
    {
        await using var database = new Npgsql.NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new Npgsql.NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }
}
