using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class Operation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal ConsumerDatabase Database { get; }
    internal ITenantContextAccessor Tenancy { get; }

    internal Operation(
        string connection,
        string? partition,
        bool registerRls = true,
        bool validateWrites = true,
        Action<DbContextOptionsBuilder>? configure = null,
        RlsScope scope = RlsScope.Transaction
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddDbContext<ConsumerDatabase>(options =>
        {
            options.UseNpgsql(connection);
            configure?.Invoke(options);
        });
        if (registerRls)
            services.AddPostgresTenantRls<ConsumerDatabase>(scope);

        if (validateWrites)
            services.AddTenantOwnershipSaveGuard<ConsumerDatabase>();
        else
            // Deliberate faulty consumer, to prove PostgreSQL rejects writes without the EF guard.
            services.AddSaveCapability<ConsumerDatabase, OmittedOwnershipGuard<ConsumerDatabase>>();

        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        var accessor = _scope.ServiceProvider.GetRequiredService<TenantContextAccessor>();
        if (partition == "tenantless")
            accessor.Initialize(TenantContext.Tenantless());
        else if (partition is not null)
            accessor.Initialize(TenantContext.ForTenant(new(partition)));

        Tenancy = accessor;
        Database = _scope.ServiceProvider.GetRequiredService<ConsumerDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
