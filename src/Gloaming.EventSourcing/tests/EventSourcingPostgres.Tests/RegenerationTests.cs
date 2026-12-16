using System.Data.Common;
using System.Transactions;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.Postgres.Tests.RebuildConsumer;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EventSourcing.Postgres.Tests;

// Independent direct-JSON adopter: no Wholesale, tenancy, codec, actor or host policy.
public sealed class RegenerationTests(PostgreSqlFixture postgres)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeExecutorCompletesRepairWithoutAConsumerTransaction(bool missing)
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(
            connection,
            missing ? "DELETE FROM ledger.balances" : "UPDATE ledger.balances SET \"State\" = '[]'"
        );
        var native = new SaveObservation();
        await using var provider = Services(connection, native).BuildServiceProvider();
        var result = await Executor(provider).RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, result.CapturedHead!.Version);
        Assert.Null(result.Error);
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(connection, id);
        var repeated = await Executor(provider)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, repeated.Status);
        await AssertCommittedAsync(connection, id);
    }

    [Fact]
    public async Task ScopeFactoryInitializesBeforeNativeResolutionInEveryFreshAttempt()
    {
        var (connection, id) = await SeedAsync(postgres);
        int writes = 0;
        var native = new SaveObservation
        {
            BeforeSave = async () =>
            {
                if (writes++ == 0)
                    await MoveAsync(connection, id);
            },
        };
        var services = Services(connection, native);
        services.AddScoped<ScopeState>();
        services.AddDbContext<LedgerDatabase>(
            (scope, _) => Assert.True(scope.GetRequiredService<ScopeState>().Initialized)
        );
        await using var provider = services.BuildServiceProvider();
        var initializations = new List<ScopeState>();
        var result = await Executor(provider, scope =>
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
        Assert.Equal(2, native.Contexts.Distinct().Count());
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(connection, id, 16, 3);
    }

    [Fact]
    public async Task NativeConcurrencyFromTheScopeFactoryDoesNotBecomeAnAutomaticRetry()
    {
        var (connection, id) = await SeedAsync(postgres);
        var error = new DbUpdateConcurrencyException("Unrelated initializer failure.");
        var native = new SaveObservation();
        await using var provider = Services(connection, native).BuildServiceProvider();
        var result = await Executor(provider, _ => throw error)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Same(error, result.Error);
        Assert.Empty(native.Contexts);
        await AssertCommittedAsync(connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealConcurrencyEntriesFromAnotherContextAreNotRegenerationConflicts(
        bool duringSave
    )
    {
        var (connection, id) = await SeedAsync(postgres);
        async Task UnrelatedConflict()
        {
            await using var other = Open(connection);
            await using var transaction = await other.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(other);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            await ExecuteAsync(
                connection,
                "UPDATE ledger.event_streams SET concurrency_stamp = gen_random_uuid()"
            );
            await other.SaveChangesAsync(Token);
        }

        var services = Services(
            connection,
            new SaveObservation { BeforeSave = duringSave ? UnrelatedConflict : null }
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

        await using var provider = services.BuildServiceProvider();
        var result = await Executor(provider)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.NotEmpty(Assert.IsType<DbUpdateConcurrencyException>(result.Error).Entries);
        await AssertCommittedAsync(connection, id);
    }

    [Fact]
    public async Task CancellationBeforeScopeCreationHasZeroAttempts()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var result = await Executor(provider, _ =>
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
        var (connection, id) = await SeedAsync(postgres);
        var native = new SaveObservation { BeforeSave = () => MoveAsync(connection, id) };
        await using var provider = Services(connection, native).BuildServiceProvider();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The executor disposes a failed attempt's scope before its retry delay begins.
        var scopes = new SignalledScopes(provider.GetRequiredService<IServiceScopeFactory>(), () =>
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
        await AssertCommittedAsync(connection, id, 16, 3);
    }

    [Fact]
    public async Task MissingAggregateIsNotFoundWithoutSaveCommitOrRetry()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"State\" = '{\"Amount\":99}'");
        var native = new SaveObservation();
        var transactions = new TransactionObservation();
        await using var provider = Services(connection, native, transactions)
            .BuildServiceProvider();
        var result = await Executor(provider)
            .RegenerateAsync(Guid.NewGuid(), new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.NotFound, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Null(result.CapturedHead);
        Assert.Null(result.Error);
        Assert.Empty(native.Contexts);
        Assert.Equal(0, transactions.Commits);
        await AssertCommittedAsync(connection, id, 99);
    }

    [Fact]
    public async Task LostCommitAcknowledgmentIsIndeterminateAndIsNotRetried()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"State\" = '{\"Amount\":99}'");
        var transactions = new TransactionObservation { LoseAcknowledgment = true };
        await using var provider = Services(connection, transactions).BuildServiceProvider();
        var result = await Executor(provider)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Indeterminate, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, result.CapturedHead!.Version);
        Assert.IsType<IOException>(result.Error);
        Assert.Equal(1, transactions.Commits);
        // PostgreSQL really committed; only the acknowledgment was lost.
        await AssertCommittedAsync(connection, id);

        transactions.LoseAcknowledgment = false;
        var replayed = await Executor(provider)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, replayed.Status);
        await AssertCommittedAsync(connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupErrorPreservesKnownCommitOutcomeAndDoesNotRetry(bool commit)
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"State\" = '{\"Amount\":99}'");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation { AfterSave = commit ? null : cancellation.CancelAsync };
        var services = Services(connection, native);
        services.AddScoped<CleanupFailure>();
        await using var provider = services.BuildServiceProvider();
        var result = await Executor(provider, scope =>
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
        await AssertCommittedAsync(connection, id, commit ? 15 : 99);
    }

    [Fact]
    public async Task AmbientTransactionIsRejectedBeforeConsumerInitialization()
    {
        var (connection, id) = await SeedAsync(postgres);
        await using var provider = Services(connection).BuildServiceProvider();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var result = await Executor(provider, _ => throw new IOException("Must not run."))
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
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Executor(provider)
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
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Executor(provider).RegenerateAsync(Guid.Empty, new(), cancellationToken: Token)
        );
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            Executor(provider).RegenerateAsync(Guid.NewGuid(), null!, cancellationToken: Token)
        );
    }

    [Fact]
    public async Task AheadInlineStateIsAFailureThatIsNotRetried()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"Version\" = 4");
        var native = new SaveObservation();
        await using var provider = Services(connection, native).BuildServiceProvider();
        var result = await Executor(provider)
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.IsType<InvalidDataException>(result.Error);
        Assert.Empty(native.Contexts);
    }

    [Fact]
    public async Task ContentionOnEveryAttemptExhaustsTheBudgetAsConflict()
    {
        var (connection, id) = await SeedAsync(postgres);
        var native = new SaveObservation { BeforeSave = () => MoveAsync(connection, id) };
        await using var provider = Services(connection, native).BuildServiceProvider();
        var result = await Executor(provider)
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Conflict, result.Status);
        Assert.Equal(2, result.Attempts);
        // The losing rebuild never returned, so no head was saved.
        Assert.Null(result.CapturedHead);
        Assert.NotEmpty(Assert.IsType<DbUpdateConcurrencyException>(result.Error).Entries);
        Assert.Equal(2, native.Contexts.Distinct().Count());
        AssertDisposed(native.Contexts);

        // Only the competing appends committed; neither stale repair did.
        await AssertCommittedAsync(connection, id, 17, 4);
    }

    [Fact]
    public async Task ALostInsertOfMissingStateIsAConflictThatRetries()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "TRUNCATE ledger.balances");
        bool competed = false;
        var native = new SaveObservation
        {
            // Another writer inserts the missing state first, so this attempt loses on its key.
            BeforeSave = async () =>
            {
                if (competed)
                    return;
                competed = true;
                await ExecuteAsync(
                    connection,
                    $"INSERT INTO ledger.balances (\"LedgerId\", \"Version\", \"RecordedAt\", \"State\") VALUES ('{id}', 1, now(), '[]')"
                );
            },
        };
        await using var provider = Services(connection, native).BuildServiceProvider();

        var result = await Executor(provider)
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(2, result.Attempts);
        await AssertCommittedAsync(connection, id);
    }

    // ADR 0017: only a stale header or a lost insert retries. Npgsql 11 reports 40001 and 40P01
    // as DbUpdateConcurrencyException; neither is a competing stream writer. 23514 is the control.
    [Theory]
    [InlineData("40001")]
    [InlineData("40P01")]
    [InlineData("23514")]
    public async Task ADatabaseFailureWithoutACompetingWriterFailsWithoutRetry(string sqlState)
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(
            connection,
            $"""
            CREATE FUNCTION ledger.refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected' USING ERRCODE = '{sqlState}'; END; $$;
            CREATE TRIGGER refuse BEFORE UPDATE ON ledger.event_streams
            FOR EACH ROW EXECUTE FUNCTION ledger.refuse();
            """
        );
        var native = new SaveObservation();
        await using var provider = Services(connection, native).BuildServiceProvider();

        var result = await Executor(provider)
            .RegenerateAsync(id, new() { MaxAttempts = 2 }, cancellationToken: Token);

        Assert.Equal(AggregateRegenerationStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
        var save = Assert.IsAssignableFrom<DbUpdateException>(result.Error);
        Assert.NotEmpty(save.Entries);
        Assert.Equal(
            sqlState,
            Assert.IsAssignableFrom<DbException>(save.GetBaseException()).SqlState
        );
        Assert.False(EventStreamConflicts.IsStreamConflict(save));
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(connection, id);
    }

    [Fact]
    public async Task FailedScopeInitializationDisposesBeforeReturningFailure()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopeProbe>();
        await using var provider = services.BuildServiceProvider();
        ScopeProbe? probe = null;
        var error = new InvalidOperationException("Injected scope establishment failure.");
        var result = await Executor(provider, scope =>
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

    private static ServiceCollection Services(string connection, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddDbContext<LedgerDatabase>(options =>
            options.UseNpgsql(connection).AddInterceptors(interceptors)
        );
        services.AddAggregateRebuilder<Ledger, LedgerRebuilder>();
        return services;
    }

    private static AggregateRegenerator<Ledger, LedgerDatabase> Executor(
        ServiceProvider provider,
        Action<IServiceProvider>? initialize = null
    )
    {
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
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

    private static async Task MoveAsync(string connection, Guid id)
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static void AssertDisposed(IEnumerable<DbContext> contexts)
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

    private sealed class SaveObservation : SaveChangesInterceptor
    {
        internal Func<Task>? BeforeSave { get; init; }
        internal Func<Task>? AfterSave { get; init; }
        internal List<DbContext> Contexts { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Contexts.Add(eventData.Context!);
            Assert.Equal(
                IsolationLevel.ReadCommitted,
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
