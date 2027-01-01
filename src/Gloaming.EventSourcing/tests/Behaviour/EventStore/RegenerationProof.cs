using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The consumer both regeneration classes run: its registrations, its executor over an optional
// scope initializer and its observation of each attempt's save.
public abstract class RegenerationProof(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    // The isolation level the regenerator's ReadCommitted transaction reports on this database.
    protected IsolationLevel Isolation => provider.ReportedIsolation(IsolationLevel.ReadCommitted);

    protected ServiceCollection Services(string connection, params IInterceptor[] interceptors) =>
        Services(connection, maxRetryCount: 0, interceptors);

    // The same over a context whose execution strategy has this many retries.
    protected ServiceCollection Services(
        string connection,
        int maxRetryCount,
        params IInterceptor[] interceptors
    )
    {
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options =>
            options.UseLedger(provider, connection, maxRetryCount).AddInterceptors(interceptors)
        );
        services.AddAggregateRebuilder<Ledger, LedgerRebuilder>();
        return services;
    }

    protected static AggregateRegenerator<Ledger, LedgerDatabase> Executor(
        ServiceProvider container,
        Action<IServiceProvider>? initialize = null
    )
    {
        var scopes = container.GetRequiredService<IServiceScopeFactory>();
        return new(initialize is null ? scopes : new InitializedScopes(scopes, initialize));
    }

    private sealed class InitializedScopes(
        IServiceScopeFactory scopes,
        Action<IServiceProvider> initialize
    ) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var scope = scopes.CreateScope();
            try
            {
                initialize(scope.ServiceProvider);
                return scope;
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }
    }

    protected static void AssertDisposed(IEnumerable<DbContext> contexts)
    {
        foreach (var context in contexts)
            Assert.Throws<ObjectDisposedException>(() => context.ChangeTracker.Entries().ToArray());
    }

    protected sealed class SaveObservation(IsolationLevel isolation) : SaveChangesInterceptor
    {
        public Func<Task>? BeforeSave { get; init; }
        public Func<Task>? AfterSave { get; init; }
        public Action? AfterFailure { get; init; }
        public List<DbContext> Contexts { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Contexts.Add(eventData.Context!);
            // EF raises this event, not the interceptor's SaveChangesFailed, for a lost update.
            if (AfterFailure is not null)
                eventData.Context!.SaveChangesFailed += (_, _) => AfterFailure();

            Assert.Equal(
                isolation,
                eventData.Context!.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel
            );
            if (BeforeSave is not null)
                await BeforeSave();

            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (AfterSave is not null)
                await AfterSave();

            return result;
        }
    }

    protected sealed class CleanupFailure : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new IOException("Injected scope cleanup failure."));
    }

    protected sealed class DelegateRebuilder(
        Func<Guid, CancellationToken, Task<AggregateRebuildResult?>> action
    ) : IAggregateRebuilder<Ledger>
    {
        public Task<AggregateRebuildResult?> RebuildAsync(
            Guid id,
            CancellationToken cancellationToken = default
        ) => action(id, cancellationToken);
    }

    protected sealed class TransactionObservation : DbTransactionInterceptor
    {
        internal Exception? AcknowledgmentLoss { get; set; }
        internal int Commits { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Commits++;
            return AcknowledgmentLoss is { } loss ? Task.FromException(loss) : Task.CompletedTask;
        }
    }
}
