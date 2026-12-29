using System.Data.Common;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

// One operation scope holding the owning notes context, as registered by an application, and
// building adopting contexts on its connection with the documented options recipe. Another gives a
// further scope of the same application; two operations that a test constructs are two applications.
internal sealed class AdoptionOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly bool _ownsProvider;
    private readonly AsyncServiceScope _scope;
    internal ConsumerDatabase Notes { get; }

    internal AdoptionOperation(
        ProofDatabase proof,
        string partition,
        RlsScope scope = RlsScope.Transaction
    )
        : this(CreateProvider(proof.Runtime, scope), ownsProvider: true, partition) { }

    // A null partition leaves the tenant context unset, and "tenantless" designates it so.
    private AdoptionOperation(ServiceProvider provider, bool ownsProvider, string? partition)
    {
        _provider = provider;
        _ownsProvider = ownsProvider;
        _scope = _provider.CreateAsyncScope();
        var accessor = _scope.ServiceProvider.GetRequiredService<TenantContextAccessor>();
        if (partition == "tenantless")
            accessor.Initialize(TenantContext.Tenantless());
        else if (partition is not null)
            accessor.Initialize(TenantContext.ForTenant(new(partition)));

        Notes = _scope.ServiceProvider.GetRequiredService<ConsumerDatabase>();
    }

    internal AdoptionOperation Another(string? partition) =>
        new(_provider, ownsProvider: false, partition);

    private static ServiceProvider CreateProvider(string runtime, RlsScope scope)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRls<ConsumerDatabase>(scope);
        services.AddTenantOwnershipSaveGuard<ConsumerDatabase>();
        services.AddPostgresTenantRls<JournalDatabase>();
        services.AddTenantOwnershipSaveGuard<JournalDatabase>();
        services.AddPostgresTenantRls<LedgerDatabase>();
        services.AddPostgresTenantRls<PlainDatabase>();
        services.AddDbContext<ConsumerDatabase>(options => options.UseNpgsql(runtime));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    // The adopting-context recipe: native options on the shared connection, then UseRls with the
    // operation's provider. Options built without UseRls would skip setup and the command guard.
    internal TContext Adopting<TContext>(DbConnection connection)
        where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>().UseNpgsql(connection);
        options.UseRls<TContext>(_scope.ServiceProvider);
        return ActivatorUtilities.CreateInstance<TContext>(_scope.ServiceProvider, options.Options);
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        if (_ownsProvider)
            await _provider.DisposeAsync();
    }
}
