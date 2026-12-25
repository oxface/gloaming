using System.Data.Common;
using Gloaming.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Tenancy.Behaviour;

// Runs the tenant guard through the public save path without a database: a native save runs the
// save coordinator, which detects changes once when automatic detection is on and runs the guard
// with it suspended, and an interceptor stops the save where EF would open the connection. Saves
// that reach a database are proven by the database-backed ownership suites.
public static class ModelOnlySave
{
    // Options for this database's EF provider that never open a connection.
    public static DbContextOptions Options(TestDatabase provider, bool cacheServices = true) =>
        provider
            .Use(new DbContextOptionsBuilder(), provider.UnreachableConnection)
            .EnableServiceProviderCaching(cacheServices)
            .AddInterceptors(StopBeforeConnecting.Instance)
            .Options;

    // Saves the detected changes through the save coordinator. It returns when every capability,
    // including the tenant guard, accepted them; a guard failure propagates unchanged.
    public static void ValidateDetectedTenantChanges(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // A context without the save coordinator would pass vacuously.
        Assert.Contains(
            context
                .GetService<IDbContextOptions>()
                .FindExtension<CoreOptionsExtension>()!
                .Interceptors!,
            interceptor =>
                interceptor is SaveChangesInterceptor
                && interceptor.GetType().Assembly
                    == typeof(SaveCoordinatorDbContextOptionsBuilderExtensions).Assembly
        );
        try
        {
            context.SaveChanges();
        }
        catch (ConnectionNotOpenedException) { }
    }

    private sealed class ConnectionNotOpenedException()
        : Exception(
            "The save passed the save coordinator; a model-only proof opens no connection."
        );

    private sealed class StopBeforeConnecting : DbConnectionInterceptor
    {
        internal static readonly StopBeforeConnecting Instance = new();

        public override InterceptionResult ConnectionOpening(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        ) => throw new ConnectionNotOpenedException();

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) => throw new ConnectionNotOpenedException();
    }
}
