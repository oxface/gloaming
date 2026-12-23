using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Maintenance;

// Trusted local host: selects policy and presentation; Gloaming executes regeneration.
public static class StockRegeneration
{
    public static ServiceCollection CreateServices(string connection)
    {
        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddInventoryDatabase(connection);
        services.AddStockPositionRebuilding();
        return services;
    }

    public static async Task<int> RunAsync(
        IServiceScopeFactory scopes,
        string organizationKey,
        Guid id,
        TextWriter output,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(output);

        var (result, outcome, exit, reason) = await RegenerateAsync(
            scopes,
            organizationKey,
            id,
            cancellationToken
        );
        output.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    organizationKey,
                    stockPositionId = id,
                    attempts = result?.Attempts,
                    outcome,
                    version = result?.CapturedHead?.Version,
                    reason,
                }
            )
        );
        output.Flush();
        return exit;
    }

    // The reported reason deliberately excludes provider messages and payload/connection details.
    private static async Task<(
        AggregateRegenerationResult? Result,
        string Outcome,
        int Exit,
        string? Reason
    )> RegenerateAsync(
        IServiceScopeFactory scopes,
        string organizationKey,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        AggregateRegenerationResult? result = null;
        try
        {
            result = await StockPositionMaintenance.RegenerateAsync(
                scopes,
                organizationKey,
                id,
                new AggregateRegenerationOptions
                {
                    MaxAttempts = 3,
                    RetryDelay = TimeSpan.FromMilliseconds(100),
                },
                cancellationToken
            );
            return result.Status switch
            {
                AggregateRegenerationStatus.Completed => (
                    result,
                    "completed",
                    0,
                    result.CleanupFailure?.GetType().Name
                ),
                AggregateRegenerationStatus.NotFound => (result, "not-found", 2, null),
                AggregateRegenerationStatus.Conflict => (result, "failed", 1, "writer-conflict"),
                _ => throw new InvalidDataException("Unknown regeneration outcome."),
            };
        }
        catch (CommitNotConfirmedException failure)
        {
            string? cause =
                failure.InnerException is OperationCanceledException
                    ? "cancellation"
                    : failure.InnerException?.GetType().Name;
            return (result, "indeterminate", 4, cause);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (result, "cancelled", 130, "cancellation");
        }
        catch (Exception failure)
        {
            return (result, "failed", 1, failure.GetType().Name);
        }
    }
}
