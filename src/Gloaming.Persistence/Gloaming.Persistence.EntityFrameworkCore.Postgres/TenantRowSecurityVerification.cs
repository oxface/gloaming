using System.Data.Common;
using System.Transactions;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// The checks of TenantRowSecurityInventory.VerifyAsync as one of the registered storage
// verifications, on the connection that the application passes to the one call.
internal sealed class TenantRowSecurityVerification<TContext>(IServiceScopeFactory scopes)
    : IStorageVerification
    where TContext : DbContext
{
    public string Name => $"tenant row security of {typeof(TContext)}";

    public async Task<IReadOnlyList<string>> FindDifferencesAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (Transaction.Current is not null)
            throw new InvalidOperationException(
                "Verifying tenant row security requires a connection without an ambient transaction; it begins its own."
            );

        if (connection is not NpgsqlConnection native)
            throw new InvalidOperationException(
                "Verifying tenant row security needs a native PostgreSQL connection."
            );

        var targets = await ReadTargetsAsync();
        var (violations, _) = await TenantRowSecurityInventory.CheckSessionAsync(
            native,
            targets,
            cancellationToken
        );
        return violations;
    }

    // Only a context can build its model, and its options decide what the model selects. So the
    // container creates one as it does for the application, in a scope that ends before the checks
    // and in which nothing established a tenant.
    private async Task<IReadOnlyList<TenantRowSecurityExtensions.PolicyTarget>> ReadTargetsAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        TContext context;
        try
        {
            context = scope.ServiceProvider.GetRequiredService<TContext>();
            _ = context.Model;
        }
        catch (Exception failure)
        {
            throw new InvalidOperationException(
                $"The verification of tenant row security could not create {typeof(TContext)}, whose model names the tables. It creates the context in a scope of its own, without a current tenant: register the context in the service provider, and need no tenant in its constructor, OnConfiguring or OnModelCreating.",
                failure
            );
        }

        try
        {
            return TenantRowSecurityInventory.SelectedTargets(context);
        }
        catch (ArgumentException failure)
        {
            // VerifyAsync takes the context as its argument. The one call has none to refuse.
            throw new InvalidOperationException(
                $"The verification of tenant row security can't use the model of {typeof(TContext)}.",
                failure
            );
        }
    }
}
