using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Messaging.Rendering;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

public sealed class InboxRecoveryProcessTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
{
    [Fact]
    public async Task AccountingSqlFaultStopsProcessAndRepairAllowsRestartWithTheSameDelivery()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var topology = await WorkerTopology.CreateAsync(postgres, rabbit, token);
        await topology.SetupAsync(token);
        Guid messageId = Guid.NewGuid();
        await RetainAsync(topology.Rendering, messageId, Guid.NewGuid(), token);
        var original = await ReadAsync(topology.Rendering, messageId, token);
        await RetainAsync(topology.Rendering, Guid.NewGuid(), Guid.NewGuid(), token);
        await ExecuteAsync(
            topology.Rendering,
            """
            ALTER TABLE rendering.jobs ADD CONSTRAINT renderer_unavailable CHECK (false) NOT VALID;
            ALTER TABLE rendering.incoming_work ADD CONSTRAINT accounting_unavailable CHECK (failure_count = 0);
            """,
            token
        );

        // The faulted worker stops the host, and the sample sets exit status 1 as the Hosting
        // recipe documents. This fault may stop the host before its startup message.
        var first = topology.Worker("process", "proof-accounting-fault");
        Assert.Equal(1, await first.WaitForExitAsync(token));
        await topology.AssertCountsAsync(2, 0, 0, token);
        var unrecorded = await ReadAsync(topology.Rendering, messageId, token);
        Assert.Equal(original.Revision, unrecorded.Revision);
        Assert.Equal(0, unrecorded.FailureCount);
        Assert.Null(unrecorded.LastFailedAt);
        Assert.Null(unrecorded.DeadLetteredAt);

        await ExecuteAsync(
            topology.Rendering,
            """
            ALTER TABLE rendering.jobs DROP CONSTRAINT renderer_unavailable;
            ALTER TABLE rendering.incoming_work DROP CONSTRAINT accounting_unavailable;
            """,
            token
        );
        var restarted = await topology.StartWorkerAsync(
            "process",
            "proof-accounting-repaired",
            token
        );
        await topology.WaitForJobsAsync(2, token);
        await restarted.StopAsync(token);
        var completed = await ReadAsync(topology.Rendering, messageId, token);
        Assert.NotNull(completed.ProcessedAt);
        Assert.Equal(original.Revision + 1, completed.Revision);
        Assert.Equal(0, completed.FailureCount);
        Assert.Equal(0, completed.RedriveCount);
        Assert.Equal(original.SubscriptionKey, completed.SubscriptionKey);
        Assert.Equal(original.ProducerKey, completed.ProducerKey);
        Assert.Equal(original.MessageId, completed.MessageId);
        Assert.Equal(original.ReceivedAt, completed.ReceivedAt);
        Assert.True(JsonElement.DeepEquals(original.Payload, completed.Payload));
    }

    private static async Task RetainAsync(
        string connection,
        Guid messageId,
        Guid exportId,
        CancellationToken token
    )
    {
        var services = new ServiceCollection();
        InboxTestHost.Register(services, connection);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<RenderDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await scope
            .ServiceProvider.GetRequiredService<IInbox<RenderDbContext>>()
            .ReceiveAsync(
                transaction.GetDbTransaction(),
                RenderExportHandler.Subscription,
                new IncomingMessage(
                    messageId,
                    "exports",
                    "exports.render",
                    1,
                    JsonSerializer.SerializeToElement(new { ExportRequestId = exportId, Pages = 2 })
                ),
                token
            );
        await transaction.CommitAsync(token);
    }

    private static async Task<InboxMessageRecord> ReadAsync(
        string connection,
        Guid id,
        CancellationToken token
    )
    {
        await using var database = RenderDbContext.Create(connection);
        return await database
            .Set<InboxMessageRecord>()
            .SingleAsync(row => row.MessageId == id, token);
    }

    private static async Task ExecuteAsync(string connection, string sql, CancellationToken token)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(token);
    }
}
