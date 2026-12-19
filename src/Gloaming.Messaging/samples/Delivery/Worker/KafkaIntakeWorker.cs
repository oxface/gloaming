using Confluent.Kafka;
using Gloaming.Samples.Messaging.Worker.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Samples.Messaging.Worker;

/// <summary>
/// Runs <see cref="KafkaRenderReceiver.Run"/> on a dedicated thread, because <c>Consume</c>
/// blocks while it waits, and closes the consumer when the loop ends. The sample fails stop: a
/// failed record, inadmissible or not, faults this worker with the loop's exception and commits
/// no position for it, so under <see cref="BackgroundServiceExceptionBehavior.StopHost"/> the
/// host stops and later records in the partition wait until the deployment acts.
/// </summary>
public sealed class KafkaIntakeWorker(
    IConsumer<byte[], byte[]> consumer,
    IServiceScopeFactory scopes
) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(
            () => Run(stoppingToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    private void Run(CancellationToken stoppingToken)
    {
        try
        {
            new KafkaRenderReceiver(consumer, scopes).Run(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            // Leave the group now, so a new member takes the partition at once and resumes from
            // the committed position. Nothing else commits: the receiver stores no offsets.
            consumer.Close();
        }
    }
}
