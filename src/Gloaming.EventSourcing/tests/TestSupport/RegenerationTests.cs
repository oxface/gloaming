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
        Assert.Null(result.CleanupFailure);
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
        int attempts = 0;
        var thrown = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Executor(container, _ =>
                {
                    attempts++;
                    throw error;
                })
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Same(error, thrown);
        Assert.Equal(1, attempts);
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
        int attempts = 0;
        var failure = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Executor(container, _ => attempts++)
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Equal(1, attempts);
        Assert.NotEmpty(failure.Entries);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task CancellationBeforeScopeCreationIsThrownWithoutAnAttempt()
    {
        await using var container = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Executor(container, _ => throw new InvalidOperationException("Must not run."))
                .RegenerateAsync(Guid.NewGuid(), new(), cancellationToken: cancellation.Token)
        );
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.WaitAsync(TimeSpan.FromSeconds(5), Token)
        );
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
        Assert.Null(result.CleanupFailure);
        Assert.Empty(native.Contexts);
        Assert.Equal(0, transactions.Commits);
        await AssertCommittedAsync(provider, connection, id, 99);
    }

    // Cancellation that interrupts the commit leaves the same uncertainty as a lost response.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostCommitAcknowledgmentIsThrownAsUnconfirmedAndIsNotRetried(bool cancelled)
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        Exception loss = cancelled
            ? new OperationCanceledException("Injected cancellation after the real commit.")
            : new IOException("Injected acknowledgment loss after the real commit.");
        var transactions = new TransactionObservation { AcknowledgmentLoss = loss };
        await using var container = Services(connection, transactions).BuildServiceProvider();
        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container)
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Same(loss, uncertain.InnerException);
        Assert.Equal(1, transactions.Commits);
        // PostgreSQL really committed; only the acknowledgment was lost.
        await AssertCommittedAsync(provider, connection, id);

        transactions.AcknowledgmentLoss = null;
        var replayed = await Executor(container)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, replayed.Status);
        await AssertCommittedAsync(provider, connection, id);
    }

    // A cleanup failure is kept beside an acknowledged commit, never replaces the operation's own
    // failure, and is thrown when the attempt committed nothing.
    [Theory]
    [InlineData("commit")]
    [InlineData("cancel")]
    [InlineData("not-found")]
    public async Task CleanupErrorPreservesTheKnownOutcomeAndDoesNotRetry(string outcome)
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation)
        {
            AfterSave = outcome == "cancel" ? cancellation.CancelAsync : null,
        };
        var services = Services(connection, native);
        services.AddScoped<CleanupFailure>();
        await using var container = services.BuildServiceProvider();
        int attempts = 0;
        var operation = Executor(container, scope =>
            {
                attempts++;
                _ = scope.GetRequiredService<CleanupFailure>();
            })
            .RegenerateAsync(
                outcome == "not-found" ? Guid.NewGuid() : id,
                new() { MaxAttempts = 3 },
                cancellationToken: cancellation.Token
            );
        if (outcome == "commit")
        {
            var result = await operation;
            Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
            Assert.Equal(2, result.CapturedHead!.Version);
            Assert.IsType<IOException>(result.CleanupFailure);
        }
        else if (outcome == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        else
            await Assert.ThrowsAsync<IOException>(() => operation);

        Assert.Equal(1, attempts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id, outcome == "commit" ? 15 : 99);
    }

    // The same lost race with and without a cleanup failure: only a clean attempt is retried.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACleanupFailureEndsTheRetriesOfALostRace(bool cleanupFails)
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
        services.AddScoped<CleanupFailure>();
        await using var container = services.BuildServiceProvider();
        int attempts = 0;
        var operation = Executor(container, scope =>
            {
                attempts++;
                if (cleanupFails)
                    _ = scope.GetRequiredService<CleanupFailure>();
            })
            .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token);
        if (cleanupFails)
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => operation);
            Assert.Equal("Injected scope cleanup failure.", failure.Message);
        }
        else
            Assert.Equal(AggregateRegenerationStatus.Completed, (await operation).Status);

        Assert.Equal(cleanupFails ? 1 : 2, attempts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    // The rebuild ends without observing the token. Cancellation is still thrown, after a cleanup
    // whose own failure stays secondary.
    [Theory]
    [InlineData("not-found")]
    [InlineData("conflict")]
    public async Task CancellationBeforeAnUncommittedOutcomeIsThrownAfterCleanup(string outcome)
    {
        var (connection, id) = await SeedAsync(provider);
        bool conflict = outcome == "conflict";
        if (conflict && provider.SingleWriter)
        {
            await AssertUnopposedAsync(connection, id);
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => MoveAsync(connection, id),
            AfterFailure = cancellation.Cancel,
        };
        var transactions = new TransactionObservation();
        var services = Services(connection, native, transactions);
        services.AddScoped<CleanupFailure>();
        if (!conflict)
            services.AddScoped<IAggregateRebuilder<Ledger>>(_ => new DelegateRebuilder(
                async (_, _) =>
                {
                    await cancellation.CancelAsync();
                    return null;
                }
            ));

        await using var container = services.BuildServiceProvider();
        LedgerDatabase? captured = null;
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Executor(container, scope =>
                {
                    _ = scope.GetRequiredService<CleanupFailure>();
                    captured = scope.GetRequiredService<LedgerDatabase>();
                })
                .RegenerateAsync(id, new(), cancellationToken: cancellation.Token)
        );
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.Equal(conflict ? 1 : 0, native.Contexts.Count);
        Assert.Equal(0, transactions.Commits);
        AssertDisposed([captured!]);
        await AssertCommittedAsync(provider, connection, id, conflict ? 16 : 15, conflict ? 3 : 2);
    }

    [Fact]
    public async Task AmbientTransactionIsRejectedBeforeConsumerInitialization()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var container = Services(connection).BuildServiceProvider();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Executor(container, _ => throw new IOException("Must not run."))
                .RegenerateAsync(id, new(), cancellationToken: Token)
        );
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
        int attempts = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Executor(container, _ => attempts++)
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Equal(1, attempts);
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

        // The lost insert is a unique violation, which only the database's own rule recognizes
        // on SQL Server: SqlClient leaves DbException.SqlState null.
        var result = await Executor(container)
            .RegenerateAsync(
                id,
                new()
                {
                    MaxAttempts = 2,
                    UniqueViolations = new DatabaseUniqueViolations(provider),
                },
                cancellationToken: Token
            );

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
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
    public async Task FailedScopeInitializationDisposesBeforeThrowingTheFailure()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopeProbe>();
        await using var container = services.BuildServiceProvider();
        ScopeProbe? probe = null;
        var error = new InvalidOperationException("Injected scope establishment failure.");
        int attempts = 0;
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Executor(container, scope =>
                {
                    attempts++;
                    probe = scope.GetRequiredService<ScopeProbe>();
                    throw error;
                })
                .RegenerateAsync(Guid.NewGuid(), new() { MaxAttempts = 3 }, Token)
        );
        Assert.Same(error, thrown);
        Assert.Equal(1, attempts);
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

    private sealed class TransactionObservation : DbTransactionInterceptor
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
