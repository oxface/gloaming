using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Postgres.Tests;

// What the delivery sample's producer leaves in its outbox. The delivery itself is in
// MessagingDelivery.IntegrationTests.
public sealed class DeliverySampleSubmissionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Submission_RolledBack_LeavesTheQueuedMessageAndTheDraftUnchanged()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        Guid draft = Guid.NewGuid(),
            oldMessage = Guid.NewGuid();
        using var historical = JsonDocument.Parse(
            """
            {"ExportRequestId":"bfc66c74-d508-47d6-9dcf-cbcd5a4b3d39","Pages":7}
            """
        );
        await using (var setup = ExportDbContext.Create(connection))
        {
            await setup.Database.MigrateAsync(Token);
            await using var transaction = await setup.Database.BeginTransactionAsync(Token);
            setup.Add(ExportRequest.Create(draft, 3));
            await new PostgresOutbox<ExportDbContext>(ExportDbContext.Outbox).EnqueueAsync(
                transaction.GetDbTransaction(),
                new OutgoingMessage(
                    oldMessage,
                    "exports.render",
                    "exports.render",
                    1,
                    historical.RootElement,
                    correlationId: "historical"
                ),
                Token
            );
            await setup.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var writer = ExportDbContext.Create(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                ExportSubmissionResult.Accepted,
                await new ExportRequestCommands(
                    writer,
                    new PostgresOutbox<ExportDbContext>(ExportDbContext.Outbox)
                ).SubmitAsync(draft, 1, Token)
            );
            await writer.SaveChangesAsync(Token);
            await transaction.RollbackAsync(Token);
        }

        await using var read = ExportDbContext.Create(connection);
        await using var rows = DeliverySampleRows.Create(connection);
        var row = await rows.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal(oldMessage, row.MessageId);
        Assert.Equal(1, row.SchemaVersion);
        Assert.Equal("historical", row.CorrelationId);
        Assert.True(JsonElement.DeepEquals(historical.RootElement, row.Payload));
        Assert.Null(row.DispatchedAt);
        var request = await read.Set<ExportRequest>().SingleAsync(Token);
        Assert.Equal(1, request.Version);
        Assert.False(request.Submitted);
    }

    [Fact]
    public async Task Submission_Committed_QueuesSchemaOneWithItsFields()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        Guid id = Guid.NewGuid();
        await using (var writer = ExportDbContext.Create(connection))
        {
            await writer.Database.MigrateAsync(Token);
            writer.Add(ExportRequest.Create(id, 3));
            await writer.SaveChangesAsync(Token);
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var commands = new ExportRequestCommands(
                writer,
                new PostgresOutbox<ExportDbContext>(ExportDbContext.Outbox)
            );
            Assert.Equal(ExportSubmissionResult.Accepted, await commands.SubmitAsync(id, 1, Token));
            await writer.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = ExportDbContext.Create(connection);
        await using var rows = DeliverySampleRows.Create(connection);
        var row = await rows.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal("exports.render", row.MessageName);
        Assert.Equal("exports.render", row.RouteKey);
        Assert.Equal(1, row.SchemaVersion);
        Assert.Equal(id, row.Payload.GetProperty("ExportRequestId").GetGuid());
        Assert.Equal(3, row.Payload.GetProperty("Pages").GetInt32());
        Assert.Equal(2, (await read.Set<ExportRequest>().SingleAsync(Token)).Version);
        Assert.False(read.Database.HasPendingModelChanges());
    }
}
