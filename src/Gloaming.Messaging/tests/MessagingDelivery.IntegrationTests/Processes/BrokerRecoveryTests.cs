using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Messaging.Exports;
using Gloaming.Samples.Messaging.Rendering;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

[Collection(typeof(BrokerOutages))]
public sealed class BrokerRecoveryTests(PostgreSqlFixture postgres, RabbitMqFixture broker)
{
    private readonly BrokerControl _rabbit = new(broker);

    [Fact]
    public async Task DispatcherAndReceiveWorker_WhenTheBrokerStops_ExitWithOneAndReplacementsDeliverTheRetainedWork()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = deadline.Token;
        await using var topology = await WorkerTopology.CreateAsync(
            postgres,
            _rabbit.ConnectionString,
            token
        );
        await topology.SetupAsync(token);
        var (api, client) = await topology.StartApiAsync(token);
        using var ownedClient = client;
        Guid firstExport = await WorkerTopology.SubmitAsync(client, 4, token);
        Guid firstMessage = await topology.MessageIdAsync(token);
        var dispatch = await topology.StartWorkerAsync("dispatch", "proof-outage-dispatch", token);
        await dispatch.WaitForOutputAsync($"Publication {firstMessage} confirmed", token);
        await dispatch.WaitWhileRunningAsync(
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
            token
        );

        await using var barrier = await DatabaseBarrier.HoldIntakeAsync(topology.Rendering, token);
        var intake = await topology.StartWorkerAsync("receive", "proof-outage-intake", token);
        await intake.WaitWhileRunningAsync(barrier.WaitForBlockedAsync, token);
        await topology.AssertCountsAsync(0, 0, 0, token);
        Guid secondExport;
        try
        {
            await _rabbit.StopApplicationAsync(token);
            // No wall-clock stop bound is documented; the test deadline bounds these waits.
            Assert.Equal(1, await dispatch.WaitForExitAsync(token));
            Assert.Equal(1, await intake.WaitForExitAsync(token));
            Assert.Contains("Broker session lost", dispatch.Output, StringComparison.Ordinal);
            Assert.Contains("Broker session lost", intake.Output, StringComparison.Ordinal);
            await WorkerTopology.WaitForBackendExitAsync(
                topology.Rendering,
                "proof-outage-intake",
                token
            );
            await topology.AssertCountsAsync(0, 0, 0, token);

            // The producer owns only PostgreSQL; commits continue while RabbitMQ is down.
            secondExport = await WorkerTopology.SubmitAsync(client, 7, token);
            var unavailable = topology.Worker("dispatch", "proof-unavailable");
            Assert.NotEqual(0, await unavailable.WaitForExitAsync(token));
            Assert.Equal(
                1,
                await WorkerTopology.SqlCountAsync(
                    topology.Exports,
                    "SELECT count(*) FROM exports.outgoing_work WHERE dispatched_at IS NULL AND attempts = 0",
                    token
                )
            );
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _rabbit.StartApplicationAsync(restore.Token);
            await barrier.ReleaseAsync(restore.Token);
        }

        var recoveredIntake = await topology.StartWorkerAsync(
            "receive",
            "proof-recovered-intake",
            token
        );
        await recoveredIntake.WaitForOutputAsync(
            $"Delivery {firstMessage} retained and acknowledged: Queued",
            token
        );
        var recoveredDispatch = await topology.StartWorkerAsync(
            "dispatch",
            "proof-recovered-dispatch",
            token
        );
        var process = await topology.StartWorkerAsync("process", "proof-recovered-process", token);
        await process.WaitWhileRunningAsync(
            waiting => topology.WaitForJobsAsync(2, waiting),
            token
        );
        await recoveredDispatch.StopAsync(token);
        await recoveredIntake.StopAsync(token);
        await process.StopAsync(token);
        await api.StopAsync(token);
        await topology.AssertCountsAsync(2, 2, 2, token);
        await topology.AssertJobAsync(firstExport, 4, token);
        await topology.AssertJobAsync(secondExport, 7, token);
        await topology.AssertQueueEmptyAsync(token);
        await using var outgoing = DeliveryRows.Create(topology.Exports);
        await using var incoming = DeliveryRows.Create(topology.Rendering);
        Assert.Equal(
            (
                await outgoing.Set<OutboxRow>().Select(row => row.MessageId).ToListAsync(token)
            ).Order(),
            (await incoming.Set<InboxRow>().Select(row => row.MessageId).ToListAsync(token)).Order()
        );
        Assert.DoesNotContain(
            "Broker session lost",
            recoveredDispatch.Output,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(
            "Broker session lost",
            recoveredIntake.Output,
            StringComparison.Ordinal
        );
    }
}
