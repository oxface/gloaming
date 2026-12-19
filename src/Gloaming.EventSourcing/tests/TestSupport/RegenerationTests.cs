using System.Data.Common;
using System.Transactions;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EventSourcing.TestSupport;

// Independent direct-JSON adopter: no Wholesale, tenancy, codec, actor or host policy.
public abstract class RegenerationTests(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeExecutorCompletesRepairWithoutAConsumerTransaction(bool missing)
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            connection,
            missing ? DeleteStateSql(provider) : SetStateSql(provider, "[]")
        );
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();
        var result = await Executor(container).RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, result.CapturedHead!.Version);
        Assert.Null(result.Error);
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id);
        var repeated = await Executor(container)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, repeated.Status);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task ScopeFactoryInitializesBeforeNativeResolutionInEveryFreshAttempt()
    {
        var (connection, id) = await SeedAsync(provider);
        if (provider.SingleWriter)
        {
            await AssertUnopposedAsync(connection, id);
            return;
        }

        int writes = 0;
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = async () =>
            {
                if (writes++ == 0)
                    await MoveAsync(connection, id);
            },
        };
        var services = Services(connection, native);
        services.AddScoped<ScopeState>();
        // EF composes this options action with the suite's own; it runs once per attempt's
        // scope, when that scope resolves the context.
        var resolutions = new List<bool>();
        services.AddDbContext<LedgerDatabase>(
            (scope, _) => resolutions.Add(scope.GetRequiredService<ScopeState>().Initialized)
        );
        await using var container = services.BuildServiceProvider();
        var initializations = new List<ScopeState>();
        var result = await Executor(container, scope =>
            {
                var state = scope.GetRequiredService<ScopeState>();
                Assert.False(state.Initialized);
                // A retry starts only after the failed attempt disposed its scope and context.
                AssertDisposed(native.Contexts);
                state.Initialized = true;
                initializations.Add(state);
            })
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, initializations.Distinct().Count());
        Assert.Equal([true, true], resolutions);
        Assert.Equal(2, native.Contexts.Distinct().Count());
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    [Fact]
    public async Task NativeConcurrencyFromTheScopeFactoryDoesNotBecomeAnAutomaticRetry()
    {
        var (connection, id) = await SeedAsync(provider);
        var error = new DbUpdateConcurrencyException("Unrelated initializer failure.");
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();
        var result = await Executor(container, _ => throw error)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Same(error, result.Error);
        Assert.Empty(native.Contexts);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealConcurrencyEntriesFromAnotherContextAreNotRegenerationConflicts(
        bool duringSave
    )
    {
        var (connection, id) = await SeedAsync(provider);
        if (provider.SingleWriter)
        {
            await AssertUnopposedAsync(connection, id);
            return;
        }

        async Task UnrelatedConflict()
        {
            await using var other = Open(provider, connection);
            await using var transaction = await other.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(other);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            string replaced = Guid.NewGuid().ToString();
            await ExecuteAsync(
                provider,
                connection,
                $"UPDATE {LedgerTable(provider, "event_streams")} SET concurrency_stamp = '{replaced}'"
            );
            await other.SaveChangesAsync(Token);
        }

        var services = Services(
            connection,
            new SaveObservation(Isolation) { BeforeSave = duringSave ? UnrelatedConflict : null }
        );
        if (!duringSave)
            services.AddScoped<IAggregateRebuilder<Ledger>>(_ => new DelegateRebuilder(
                async (_, _) =>
                {
                    await UnrelatedConflict();
                    throw new InvalidOperationException(
                        "The actual SQL conflict must throw first."
                    );
                }
            ));

        await using var container = services.BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.NotEmpty(Assert.IsType<DbUpdateConcurrencyException>(result.Error).Entries);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task CancellationBeforeScopeCreationHasZeroAttempts()
    {
        await using var container = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var result = await Executor(container, _ =>
                throw new InvalidOperationException("Must not run.")
            )
            .RegenerateAsync(Guid.NewGuid(), new(), cancellationToken: cancellation.Token);
        Assert.Equal(AggregateRegenerationStatus.Cancelled, result.Status);
        Assert.Equal(0, result.Attempts);
        Assert.Null(result.CapturedHead);
    }

    [Fact]
    public async Task CancellationDuringRetryDelayStartsNoNewScope()
    {
        var (connection, id) = await SeedAsync(provider);
        if (provider.SingleWriter)
        {
            await AssertUnopposedAsync(connection, id);
            return;
        }

        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => MoveAsync(connection, id),
        };
        await using var container = Services(connection, native).BuildServiceProvider();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The executor disposes a failed attempt's scope before its retry delay begins.
        var scopes = new SignalledScopes(container.GetRequiredService<IServiceScopeFactory>(), () =>
            retrying.TrySetResult()
        );
        var operation = new AggregateRegenerator<Ledger, LedgerDatabase>(scopes).RegenerateAsync(
            id,
            new() { MaxAttempts = 3, RetryDelay = TimeSpan.FromMinutes(1) },
            cancellation.Token
        );
        await retrying.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await cancellation.CancelAsync();
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(AggregateRegenerationStatus.Cancelled, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    [Fact]
    public async Task MissingAggregateIsNotFoundWithoutSaveCommitOrRetry()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        var native = new SaveObservation(Isolation);
        var transactions = new TransactionObservation();
        await using var container = Services(connection, native, transactions)
            .BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(Guid.NewGuid(), new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.NotFound, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Null(result.CapturedHead);
        Assert.Null(result.Error);
        Assert.Empty(native.Contexts);
        Assert.Equal(0, transactions.Commits);
        await AssertCommittedAsync(provider, connection, id, 99);
    }

    [Fact]
    public async Task LostCommitAcknowledgmentIsIndeterminateAndIsNotRetried()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        var transactions = new TransactionObservation { LoseAcknowledgment = true };
        await using var container = Services(connection, transactions).BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Indeterminate, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, result.CapturedHead!.Version);
        Assert.IsType<IOException>(result.Error);
        Assert.Equal(1, transactions.Commits);
        // PostgreSQL really committed; only the acknowledgment was lost.
        await AssertCommittedAsync(provider, connection, id);

        transactions.LoseAcknowledgment = false;
        var replayed = await Executor(container)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, replayed.Status);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupErrorPreservesKnownCommitOutcomeAndDoesNotRetry(bool commit)
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation)
        {
            AfterSave = commit ? null : cancellation.CancelAsync,
        };
        var services = Services(connection, native);
        services.AddScoped<CleanupFailure>();
        await using var container = services.BuildServiceProvider();
        var result = await Executor(container, scope =>
                _ = scope.GetRequiredService<CleanupFailure>()
            )
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: cancellation.Token);
        Assert.Equal(
            commit ? AggregateRegenerationStatus.Completed : AggregateRegenerationStatus.Cancelled,
            result.Status
        );
        Assert.Equal(1, result.Attempts);
        Assert.NotNull(result.Error);
        if (commit)
            Assert.IsType<IOException>(result.Error);
        else
            Assert.Contains(Assert.IsType<AggregateException>(result.Error).InnerExceptions, item =>
                item is IOException
            );

        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id, commit ? 15 : 99);
    }

    [Fact]
    public async Task AmbientTransactionIsRejectedBeforeConsumerInitialization()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var container = Services(connection).BuildServiceProvider();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var result = await Executor(container, _ => throw new IOException("Must not run."))
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.IsType<InvalidOperationException>(result.Error);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 4294967295)]
    public async Task InvalidPolicyIsRejectedBeforeScopeCreation(
        int attempts,
        long delayMilliseconds
    )
    {
        await using var container = new ServiceCollection().BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Executor(container)
                .RegenerateAsync(
                    Guid.NewGuid(),
                    new()
                    {
                        MaxAttempts = attempts,
                        RetryDelay = TimeSpan.FromMilliseconds(delayMilliseconds),
                    },
                    cancellationToken: Token
                )
        );
    }

    [Fact]
    public async Task NullAndEmptyArgumentsAreRejectedBeforeScopeCreation()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new AggregateRegenerator<Ledger, LedgerDatabase>(null!)
        );
        await using var container = new ServiceCollection().BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Executor(container).RegenerateAsync(Guid.Empty, new(), cancellationToken: Token)
        );
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            Executor(container).RegenerateAsync(Guid.NewGuid(), null!, cancellationToken: Token)
        );
    }

    [Fact]
    public async Task AheadInlineStateIsAFailureThatIsNotRetried()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateVersionSql(provider, 4));
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.IsType<InvalidDataException>(result.Error);
        Assert.Empty(native.Contexts);
    }

    [Fact]
    public async Task ContentionOnEveryAttemptExhaustsTheBudgetAsConflict()
    {
        var (connection, id) = await SeedAsync(provider);
        if (provider.SingleWriter)
        {
            await AssertUnopposedAsync(connection, id);
            return;
        }

        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => MoveAsync(connection, id),
        };
        await using var container = Services(connection, native).BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Conflict, result.Status);
        Assert.Equal(2, result.Attempts);
        // The losing rebuild never returned, so no head was saved.
        Assert.Null(result.CapturedHead);
        Assert.NotEmpty(Assert.IsType<DbUpdateConcurrencyException>(result.Error).Entries);
        Assert.Equal(2, native.Contexts.Distinct().Count());
        AssertDisposed(native.Contexts);

        // Only the competing appends committed; neither stale repair did.
        await AssertCommittedAsync(provider, connection, id, 17, 4);
    }

    [Fact]
    public async Task ALostInsertOfMissingStateIsAConflictThatRetries()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, DeleteStateSql(provider));
        if (provider.SingleWriter)
        {
            await AssertUnopposedAsync(connection, id);
            return;
        }

        bool competed = false;
        string balances = LedgerTable(provider, "balances");
        string insert =
            $"INSERT INTO {balances} (\"LedgerId\", \"Version\", \"RecordedAt\", \"State\") VALUES ('{id}', 1, {provider.CurrentTimeSql}, '[]')";
        var native = new SaveObservation(Isolation)
        {
            // Another writer inserts the missing state first, so this attempt loses on its key.
            BeforeSave = async () =>
            {
                if (competed)
                    return;
                competed = true;
                await ExecuteAsync(provider, connection, insert);
            },
        };
        await using var container = Services(connection, native).BuildServiceProvider();

        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);

        if (!provider.ReportsSqlState)
        {
            // The lost insert is a unique violation, which the regenerator recognizes only
            // through DbException.SqlState. SqlClient leaves it null, so on SQL Server the attempt
            // fails without a retry and the competitor's committed state stays.
            Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
            Assert.Equal(1, result.Attempts);
            Assert.True(
                provider.IsUniqueViolation(
                    Assert.IsAssignableFrom<DbException>(
                        Assert.IsAssignableFrom<DbUpdateException>(result.Error).InnerException
                    )
                )
            );
            return;
        }

        Assert.True(
            result.Status == AggregateRegenerationStatus.Completed,
            $"{result.Status} after {result.Attempts} attempts: {(result.Error is null ? "no error" : Chain(result.Error))}"
        );
        Assert.Equal(2, result.Attempts);
        await AssertCommittedAsync(provider, connection, id);
    }

    // The isolation level the regenerator's ReadCommitted transaction reports on this database.
    protected IsolationLevel Isolation => provider.ReportedIsolation(IsolationLevel.ReadCommitted);

    // On a single-writer database the attempt's transaction holds the write lock from BEGIN, so
    // a competing writer cannot begin inside it and the first attempt completes unopposed.
    private async Task AssertUnopposedAsync(string connection, Guid id)
    {
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => AssertCompetitorCannotBeginAsync(provider, connection),
        };
        await using var container = Services(connection, native).BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task FailedScopeInitializationDisposesBeforeReturningFailure()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopeProbe>();
        await using var container = services.BuildServiceProvider();
        ScopeProbe? probe = null;
        var error = new InvalidOperationException("Injected scope establishment failure.");
        var result = await Executor(container, scope =>
            {
                probe = scope.GetRequiredService<ScopeProbe>();
                throw error;
            })
            .RegenerateAsync(Guid.NewGuid(), new() { MaxAttempts = 3 }, Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Same(error, result.Error);
        Assert.True(Assert.IsType<ScopeProbe>(probe).Disposed);
    }

    protected ServiceCollection Services(string connection, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options =>
            options.UseLedger(provider, connection).AddInterceptors(interceptors)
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

    private sealed class SignalledScopes(IServiceScopeFactory scopes, Action disposed)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(scopes.CreateScope(), disposed);

        private sealed class Scope(IServiceScope inner, Action disposed)
            : IServiceScope,
                IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;

            public void Dispose()
            {
                inner.Dispose();
                disposed();
            }

            public async ValueTask DisposeAsync()
            {
                if (inner is IAsyncDisposable asynchronous)
                    await asynchronous.DisposeAsync();
                else
                    inner.Dispose();
                disposed();
            }
        }
    }

    private sealed class ScopeProbe : IDisposable
    {
        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private async Task MoveAsync(string connection, Guid id)
    {
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    protected static void AssertDisposed(IEnumerable<DbContext> contexts)
    {
        foreach (var context in contexts)
            Assert.Throws<ObjectDisposedException>(() => context.ChangeTracker.Entries().ToArray());
    }

    private sealed class ScopeState
    {
        internal bool Initialized { get; set; }
    }

    private sealed class CleanupFailure : IAsyncDisposable
    {
        public ValueTask DisposeAsync() =>
            ValueTask.FromException(new IOException("Injected scope cleanup failure."));
    }

    private sealed class DelegateRebuilder(
        Func<Guid, CancellationToken, Task<AggregateRebuildResult?>> action
    ) : IAggregateRebuilder<Ledger>
    {
        public Task<AggregateRebuildResult?> RebuildAsync(
            Guid id,
            CancellationToken cancellationToken = default
        ) => action(id, cancellationToken);
    }

    protected sealed class SaveObservation(IsolationLevel isolation) : SaveChangesInterceptor
    {
        public Func<Task>? BeforeSave { get; init; }
        public Func<Task>? AfterSave { get; init; }
        public List<DbContext> Contexts { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Contexts.Add(eventData.Context!);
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

    private sealed class TransactionObservation : DbTransactionInterceptor
    {
        internal bool LoseAcknowledgment { get; set; }
        internal int Commits { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Commits++;
            return LoseAcknowledgment
                ? throw new IOException("Injected acknowledgment loss after the real commit.")
                : Task.CompletedTask;
        }
    }
}
