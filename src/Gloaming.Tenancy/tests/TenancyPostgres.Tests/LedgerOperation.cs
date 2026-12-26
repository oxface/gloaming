using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class LedgerOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal LedgerDatabase Database { get; }

    internal LedgerOperation(
        string connection,
        string? tenant,
        bool validateWrites = true,
        Action<DbContextOptionsBuilder>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddDbContext<LedgerDatabase>(options =>
        {
            options.UseNpgsql(connection);
            configure?.Invoke(options);
        });
        services.AddPostgresTenantRls<LedgerDatabase>();
        if (validateWrites)
            services.AddTenantOwnershipSaveGuard<LedgerDatabase>();
        else
            // Deliberate faulty consumer, to prove PostgreSQL rejects writes without the EF guard.
            services.AddSaveCapability<LedgerDatabase, OmittedOwnershipGuard<LedgerDatabase>>();

        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        var accessor = _scope.ServiceProvider.GetRequiredService<TenantContextAccessor>();
        if (tenant is not null)
            accessor.Initialize(TenantContext.ForTenant(new(tenant)));

        Database = _scope.ServiceProvider.GetRequiredService<LedgerDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
