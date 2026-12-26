using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class AuditHistoryOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal AuditHistoryDatabase Database { get; }

    internal AuditHistoryOperation(string connection, string tenant)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddAuditSaveGuard<AuditHistoryDatabase>();
        services.AddPostgresTenantRls<AuditHistoryDatabase>();
        services.AddDbContext<AuditHistoryDatabase>(options => options.UseNpgsql(connection));
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(tenant)));
        Database = _scope.ServiceProvider.GetRequiredService<AuditHistoryDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
