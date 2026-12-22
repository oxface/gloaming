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
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddScoped<ITenantContextInitializer>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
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

        // Presentation deliberately excludes provider messages and payload/connection details.
        AggregateRegenerationResult? result = null;
        string outcome;
        int exit;
        string? reason;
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
            (outcome, exit, reason) = result.Status switch
            {
                AggregateRegenerationStatus.Completed => (
                    "completed",
                    0,
                    result.CleanupFailure?.GetType().Name
                ),
                AggregateRegenerationStatus.NotFound => ("not-found", 2, null),
                AggregateRegenerationStatus.Conflict => ("failed", 1, "writer-conflict"),
                _ => throw new InvalidDataException("Unknown regeneration outcome."),
            };
        }
        catch (CommitNotConfirmedException failure)
        {
            (outcome, exit, reason) = (
                "indeterminate",
                4,
                failure.InnerException is OperationCanceledException
                    ? "cancellation"
                    : failure.InnerException?.GetType().Name
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            (outcome, exit, reason) = ("cancelled", 130, "cancellation");
        }
        catch (Exception failure)
        {
            (outcome, exit, reason) = ("failed", 1, failure.GetType().Name);
        }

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
}
