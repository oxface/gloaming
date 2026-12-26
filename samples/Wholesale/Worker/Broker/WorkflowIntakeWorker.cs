using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

internal sealed partial class WorkflowIntakeWorker(
    WorkflowBroker broker,
    IServiceScopeFactory scopes,
    ILogger<WorkflowIntakeWorker> logger
) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            PollAsync(
                ReservationRoutes.ReserveStock,
                broker.ReceiveReservationAsync,
                stoppingToken
            ),
            PollAsync(
                ReservationRoutes.ReleaseReservation,
                broker.ReceiveReleaseAsync,
                stoppingToken
            ),
            PollAsync(
                ReservationRoutes.ReservationOutcomes,
                broker.ReceiveReservationReplyAsync,
                stoppingToken
            )
        );

    private async Task PollAsync(
        string route,
        Func<IServiceScopeFactory, CancellationToken, Task<bool>> receive,
        CancellationToken stoppingToken
    )
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                bool found;
                try
                {
                    found = await receive(scopes, stoppingToken);
                }
                catch (Exception failure)
                {
                    if (stoppingToken.IsCancellationRequested)
                        return;

                    IntakeFailed(logger, route, failure.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }

                if (!found)
                    await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Workflow intake failed on {Route} ({FailureType}); polling will continue."
    )]
    private static partial void IntakeFailed(ILogger logger, string route, string failureType);
}
