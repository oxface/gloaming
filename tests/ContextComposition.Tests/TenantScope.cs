using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ContextCompositionTests;

// One operation scope of the tenant context, tenantless when tenant is null.
internal sealed class TenantScope : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    internal TenantScope(string connection, RlsScope scope, string? tenant)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRls<TenantOutboxDatabase>(scope);
        services.AddDbContext<TenantOutboxDatabase>(options =>
            options.UseNpgsql(connection).AddInterceptors(Transactions)
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(
                tenant is null ? TenantContext.Tenantless() : TenantContext.ForTenant(new(tenant))
            );
    }

    internal TenantOutboxDatabase Database =>
        _scope.ServiceProvider.GetRequiredService<TenantOutboxDatabase>();

    internal TransactionCounter Transactions { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
