using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

// One process kill journey per role: processing and dispatch. Each uses new module databases
// and a private durable queue; there is no shared module state or global DbContext.
public sealed class WorkerProcessTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
{
    [Fact]
    public async Task Delivery_WhenTheProcessWorkerIsKilledBeforeCommit_IsCompletedByAReplacement()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var cancellation = deadline.Token;
        await using var topology = await WorkerTopology.CreateAsync(postgres, rabbit, cancellation);
        await topology.SetupAsync(cancellation);
        var (api, client) = await topology.StartApiAsync(cancellation);
        using (client)
            await WorkerTopology.SubmitAsync(client, 7, cancellation);

        await api.StopAsync(cancellation);
        Guid message = await topology.MessageIdAsync(cancellation);
        var dispatcher = await topology.StartWorkerAsync(
            "dispatch",
            "proof-dispatch",
            cancellation
        );
        var receiver = await topology.StartWorkerAsync("receive", "proof-receive", cancellation);
        await receiver.WaitForOutputAsync(
            $"Delivery {message} retained and acknowledged",
            cancellation
        );
        await receiver.StopAsync(cancellation);
        await dispatcher.StopAsync(cancellation);

        await using var barrier = await DatabaseBarrier.HoldAsync(
            topology.Rendering,
            publicationCompletion: false,
            cancellation
        );
        var original = await topology.StartWorkerAsync("process", "proof-killed", cancellation);
        await original.WaitWhileRunningAsync(barrier.WaitForBlockedAsync, cancellation);
        await original.KillAsync(cancellation);
        // PostgreSQL may notice the disconnect only after the blocked statement can resume.
        await barrier.ReleaseAsync(cancellation);
        await WorkerTopology.WaitForBackendExitAsync(
            topology.Rendering,
            "proof-killed",
            cancellation
        );
        await topology.AssertCountsAsync(1, 0, 0, cancellation);

        var replacement = await topology.StartWorkerAsync(
            "process",
            "proof-replacement",
            cancellation
        );
        await replacement.WaitWhileRunningAsync(
            waiting => topology.WaitForJobsAsync(1, waiting),
            cancellation
        );
        await replacement.StopAsync(cancellation);
        await topology.AssertCountsAsync(1, 1, 1, cancellation);
    }

    // The dispatch role claims the waiting messages together, and their publications share the
    // process's one RabbitMQ channel.
    [Fact]
    public async Task Publications_OfOneBatch_AreConfirmedAndCompletedTogether()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var cancellation = deadline.Token;
        await using var topology = await WorkerTopology.CreateAsync(postgres, rabbit, cancellation);
        await topology.SetupAsync(cancellation);
        var (api, client) = await topology.StartApiAsync(cancellation);
        using (client)
        {
            foreach (int pages in new[] { 2, 3, 4 })
                await WorkerTopology.SubmitAsync(client, pages, cancellation);
        }

        await api.StopAsync(cancellation);
        var dispatcher = await topology.StartWorkerAsync("dispatch", "proof-batch", cancellation);
        await dispatcher.WaitWhileRunningAsync(
            waiting =>
                WorkerTopology.EventuallyAsync(
                    async () =>
                        await WorkerTopology.SqlCountAsync(
                            topology.Exports,
                            "SELECT count(*) FROM exports.outgoing_work WHERE dispatched_at IS NOT NULL",
                            waiting
                        ) == 3,
                    waiting
                ),
            cancellation
        );
        // One transaction wrote all three completions.
        Assert.Equal(
            1,
            await WorkerTopology.SqlCountAsync(
                topology.Exports,
                "SELECT count(DISTINCT xmin::text) FROM exports.outgoing_work",
                cancellation
            )
        );

        var receiver = await topology.StartWorkerAsync("receive", "proof-receive", cancellation);
        var processor = await topology.StartWorkerAsync("process", "proof-process", cancellation);
        await processor.WaitWhileRunningAsync(
            waiting => topology.WaitForJobsAsync(3, waiting),
            cancellation
        );
        await dispatcher.StopAsync(cancellation);
        await receiver.StopAsync(cancellation);
        await processor.StopAsync(cancellation);
        await topology.AssertCountsAsync(3, 3, 3, cancellation);
        await topology.AssertQueueEmptyAsync(cancellation);
    }

    [Fact]
    public async Task Publication_WhoseDispatcherIsKilledBeforeCompletion_IsRepeatedAndProcessedOnce()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var cancellation = deadline.Token;
        await using var topology = await WorkerTopology.CreateAsync(postgres, rabbit, cancellation);
        await topology.SetupAsync(cancellation);
        var (api, client) = await topology.StartApiAsync(cancellation);
        using (client)
            await WorkerTopology.SubmitAsync(client, 9, cancellation);

        await api.StopAsync(cancellation);
        Guid message = await topology.MessageIdAsync(cancellation);
        await using var barrier = await DatabaseBarrier.HoldAsync(
            topology.Exports,
            publicationCompletion: true,
            cancellation
        );
        // The lease leaves the sample's five-second publication timer inside the dispatcher's
        // three-quarter-lease deadline, so a slow confirm is not charged before the kill.
        var original = await topology.StartWorkerAsync(
            "dispatch",
            "proof-killed",
            cancellation,
            leaseSeconds: 10
        );
        await original.WaitForOutputAsync($"Publication {message} confirmed", cancellation);
        await original.WaitWhileRunningAsync(barrier.WaitForBlockedAsync, cancellation);
        var receiver = await topology.StartWorkerAsync("receive", "proof-receive", cancellation);
        var processor = await topology.StartWorkerAsync("process", "proof-process", cancellation);
        await receiver.WaitForOutputAsync(
            $"Delivery {message} retained and acknowledged: Queued",
            cancellation
        );
        await processor.WaitWhileRunningAsync(
            waiting => topology.WaitForJobsAsync(1, waiting),
            cancellation
        );

        await original.KillAsync(cancellation);
        await barrier.ReleaseAsync(cancellation);
        await WorkerTopology.WaitForBackendExitAsync(
            topology.Exports,
            "proof-killed",
            cancellation
        );
        // Death before the completion commit leaves the committed claim for expiry.
        await using (var rows = DeliveryRows.Create(topology.Exports))
        {
            var row = await rows.Set<OutboxRow>().SingleAsync(cancellation);
            Assert.Null(row.DispatchedAt);
            Assert.NotNull(row.LeaseToken);
        }

        // Wait for the real database clock; never rewrite the lease to force eligibility.
        await WorkerTopology.EventuallyAsync(
            async () =>
                await WorkerTopology.SqlCountAsync(
                    topology.Exports,
                    "SELECT count(*) FROM exports.outgoing_work WHERE lease_until <= clock_timestamp()",
                    cancellation
                ) == 1,
            cancellation
        );
        var replacement = await topology.StartWorkerAsync(
            "dispatch",
            "proof-replacement",
            cancellation
        );
        await receiver.WaitForOutputAsync(
            $"Delivery {message} retained and acknowledged: AlreadyReceived",
            cancellation
        );
        await replacement.WaitWhileRunningAsync(
            waiting =>
                WorkerTopology.EventuallyAsync(
                    async () =>
                        await WorkerTopology.SqlCountAsync(
                            topology.Exports,
                            "SELECT count(*) FROM exports.outgoing_work WHERE dispatched_at IS NOT NULL",
                            waiting
                        ) == 1,
                    waiting
                ),
            cancellation
        );
        await replacement.StopAsync(cancellation);
        await receiver.StopAsync(cancellation);
        await processor.StopAsync(cancellation);
        await topology.AssertCountsAsync(1, 1, 1, cancellation);
        await topology.AssertQueueEmptyAsync(cancellation);
        await using var outgoing = DeliveryRows.Create(topology.Exports);
        // Attempts counts committed claims: the killed one and at least the successor's.
        Assert.True((await outgoing.Set<OutboxRow>().SingleAsync(cancellation)).Attempts >= 2);
    }
}
