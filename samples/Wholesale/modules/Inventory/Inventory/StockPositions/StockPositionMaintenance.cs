using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

/// <summary>Trusted host entry for committed maintenance; Organization admission is caller-owned.</summary>
public static class StockPositionMaintenance
{
    public static Task<AggregateRegenerationResult> RegenerateAsync(
        IServiceScopeFactory scopes,
        string organizationKey,
        Guid id,
        AggregateRegenerationOptions options,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(scopes);

        var tenant = TenantContext.ForTenant(new TenantId(organizationKey));
        return new AggregateRegenerator<StockPositionAggregate, InventoryDbContext>(
            scopes.ForTenantContext(tenant)
        ).RegenerateAsync(id, options, cancellationToken);
    }
}
