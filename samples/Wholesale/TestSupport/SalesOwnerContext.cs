using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.TestSupport;

// Sales as the table owner, through the ordinary tenant filters and save guards. The policies do not
// hold the owner, who is the container's superuser, so the module's registration without row
// security serves, and a read or save needs no transaction. The context lives in a scope of its own,
// which is disposed with this object.
internal sealed class SalesOwnerContext : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    internal SalesOwnerContext(string owner, string organization)
    {
        _provider = new ServiceCollection()
            .AddTenantContext()
            .AddSalesDatabase(owner)
            .BuildServiceProvider(validateScopes: true);
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(organization)));
        Sales = _scope.ServiceProvider.GetRequiredService<SalesDbContext>();
    }

    internal SalesDbContext Sales { get; }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
