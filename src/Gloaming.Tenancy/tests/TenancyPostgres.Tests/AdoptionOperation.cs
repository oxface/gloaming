using System.Data.Common;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

// One operation scope holding the owning notes context, as registered by an application, and
// building adopting contexts on its connection with the documented options recipe.
internal sealed class AdoptionOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal ConsumerDatabase Notes { get; }

    internal AdoptionOperation(
        ProofDatabase proof,
        string partition,
        RlsScope scope = RlsScope.Transaction
    )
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
        services.AddDbContext<ConsumerDatabase>(options => options.UseNpgsql(proof.Runtime));
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(partition)));
        Notes = _scope.ServiceProvider.GetRequiredService<ConsumerDatabase>();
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
        await _provider.DisposeAsync();
    }
}
