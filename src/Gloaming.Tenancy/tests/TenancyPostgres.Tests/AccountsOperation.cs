using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

// One operation scope of the tenant context with the ordinary runtime login.
internal sealed class AccountsOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal AccountsDatabase Database { get; }

    internal AccountsOperation(string connection, Guid tenant)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRls<AccountsDatabase>(RlsScope.TransactionOrConnection);
        services.AddTenantOwnershipSaveGuard<AccountsDatabase>();
        services.AddDbContext<AccountsDatabase>(options => options.UseNpgsql(connection));
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(tenant.ToString("D"))));
        Database = _scope.ServiceProvider.GetRequiredService<AccountsDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
