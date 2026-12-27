using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.TestSupport;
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
    public async Task ProcessWorker_WhenFailureAccountingFails_KeepsRunningAndCompletesTheDeliveryAfterRepair()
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

        // The worker logs each unconfirmed accounting as critical, waits its failure delay and
        // selects the same delivery again; the process keeps running throughout.
        var worker = await topology.StartWorkerAsync("process", "proof-accounting-fault", token);
        const string Unconfirmed = "Inbox failure accounting was not confirmed for";
        await worker.WaitWhileRunningAsync(
            waiting =>
                WorkerTopology.EventuallyAsync(
                    () =>
                        Task.FromResult(
                            worker
                                .Output.Split(Environment.NewLine)
                                .Count(line => line.Contains(Unconfirmed, StringComparison.Ordinal))
                                >= 2
                        ),
                    waiting
                ),
            token
        );
        Assert.Contains(
            $"{original.SubscriptionKey}/{original.ProducerKey}/{messageId}",
            worker.Output,
            StringComparison.Ordinal
        );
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
        // The same running worker resumes; it exits with status 0 when stopped.
        await worker.WaitWhileRunningAsync(waiting => topology.WaitForJobsAsync(2, waiting), token);
        await worker.StopAsync(token);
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

    [Fact]
    public async Task ReceiveWorker_WhenTheDatabaseRefusesIntake_ExitsWithOneAndLeavesTheDeliveryOnTheQueue()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var topology = await WorkerTopology.CreateAsync(postgres, rabbit, token);
        await topology.SetupAsync(token);
        var (api, client) = await topology.StartApiAsync(token);
        using (client)
            await WorkerTopology.SubmitAsync(client, 3, token);

        await api.StopAsync(token);
        Guid message = await topology.MessageIdAsync(token);
        await ExecuteAsync(
            topology.Rendering,
            "ALTER TABLE rendering.incoming_work ADD CONSTRAINT intake_unavailable CHECK (false) NOT VALID;",
            token
        );
        var refused = await topology.StartWorkerAsync("receive", "proof-refused", token);
        var dispatcher = await topology.StartWorkerAsync("dispatch", "proof-dispatch", token);

        Assert.Equal(1, await refused.WaitForExitAsync(token));
        // The broker stayed up, so the exit code comes from the worker's own fault.
        Assert.DoesNotContain("Broker session lost", refused.Output, StringComparison.Ordinal);
        await dispatcher.StopAsync(token);
        await topology.AssertCountsAsync(0, 0, 0, token);

        await ExecuteAsync(
            topology.Rendering,
            "ALTER TABLE rendering.incoming_work DROP CONSTRAINT intake_unavailable;",
            token
        );
        var replacement = await topology.StartWorkerAsync("receive", "proof-replacement", token);
        await replacement.WaitForOutputAsync(
            $"Delivery {message} retained and acknowledged: Queued",
            token
        );
        await replacement.StopAsync(token);
        await topology.AssertCountsAsync(1, 0, 0, token);
    }

    private static async Task RetainAsync(
        string connection,
        Guid messageId,
        Guid exportId,
        CancellationToken token
    )
    {
        var services = new ServiceCollection();
        RenderServices.AddRendering(services, connection);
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

    private static async Task<InboxRow> ReadAsync(
        string connection,
        Guid id,
        CancellationToken token
    )
    {
        await using var rows = DeliveryRows.Create(connection);
        return await rows.Set<InboxRow>().SingleAsync(row => row.MessageId == id, token);
    }

    private static async Task ExecuteAsync(string connection, string sql, CancellationToken token)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(token);
    }
}
