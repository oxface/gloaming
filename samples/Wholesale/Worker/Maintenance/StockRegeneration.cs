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

        var result = await StockPositionMaintenance.RegenerateAsync(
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

        var (outcome, exit) = result.Status switch
        {
            AggregateRegenerationStatus.Completed => ("completed", 0),
            AggregateRegenerationStatus.NotFound => ("not-found", 2),
            AggregateRegenerationStatus.Conflict => ("failed", 1),
            AggregateRegenerationStatus.Cancelled => ("cancelled", 130),
            AggregateRegenerationStatus.Failed => ("failed", 1),
            AggregateRegenerationStatus.Indeterminate => ("indeterminate", 4),
            _ => throw new InvalidDataException("Unknown regeneration outcome."),
        };
        // Presentation deliberately excludes provider messages and payload/connection details.
        string? reason =
            result.Status == AggregateRegenerationStatus.Conflict ? "writer-conflict"
            : result.Error is OperationCanceledException ? "cancellation"
            : result.Error?.GetType().Name;
        output.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    organizationKey,
                    stockPositionId = id,
                    attempts = result.Attempts,
                    outcome,
                    version = result.CapturedHead?.Version,
                    reason,
                }
            )
        );
        output.Flush();
        return exit;
    }
}
