using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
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
            PollAsync(WorkflowBroker.IssueStock, broker.ReceiveCommandAsync, stoppingToken),
            PollAsync(WorkflowBroker.StockIssues, broker.ReceiveReplyAsync, stoppingToken),
            PollAsync(WorkflowBroker.ReserveStock, broker.ReceiveReservationAsync, stoppingToken),
            PollAsync(WorkflowBroker.ReleaseReservation, broker.ReceiveReleaseAsync, stoppingToken),
            PollAsync(
                WorkflowBroker.ReservationOutcomes,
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

internal sealed partial class StockIssueDeadlineWorker(
    AdmittedOrganizations organizations,
    IServiceScopeFactory scopes,
    ILogger<StockIssueDeadlineWorker> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Scans each configured Organization. Scheduling remains consumer policy.
            foreach (OrganizationId organization in organizations.Organizations)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    scope
                        .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                        .Initialize(TenantContext.ForTenant(new TenantId(organization.Value)));
                    await scope
                        .ServiceProvider.GetRequiredService<StockIssueDeadlines>()
                        .MarkOverdueAsync(64, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception failure)
                {
                    ScanFailed(logger, failure);
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Sales deadline scan failed; retry uses a fresh scope."
    )]
    private static partial void ScanFailed(ILogger logger, Exception failure);
}
