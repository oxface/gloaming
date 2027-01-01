using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Postgres.Tests;

// The application's interceptors stand before row security, which is registered after the context.
internal sealed class KeyedOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    private KeyedOperation(string connection, string tenant, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddDbContext<KeyedDatabase>(options =>
            options.UseNpgsql(connection).AddInterceptors(interceptors)
        );
        services.AddPostgresTenantRls<KeyedDatabase>();
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new(tenant)));
        Database = _scope.ServiceProvider.GetRequiredService<KeyedDatabase>();
    }

    internal KeyedDatabase Database { get; }

    // Disposing the operation rolls the transaction back.
    internal static async Task<KeyedOperation> BeginAsync(
        string connection,
        string tenant,
        CancellationToken token,
        params IInterceptor[] interceptors
    )
    {
        var operation = new KeyedOperation(connection, tenant, interceptors);
        await operation.Database.Database.BeginTransactionAsync(token);
        return operation;
    }

    // Saves in one of the two ways that EF has.
    internal async Task<int> SaveAsync(bool synchronous, CancellationToken token) =>
        synchronous ? Database.SaveChanges() : await Database.SaveChangesAsync(token);

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
