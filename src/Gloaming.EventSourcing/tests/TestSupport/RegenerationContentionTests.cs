using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// Regeneration attempts that lose to a writer which commits inside them. A single-writer database
// admits no writer beside the attempt's transaction, so only the server databases derive this
// class; on SQLite an attempt completes unopposed (SqliteSingleWriterTests).
public abstract class RegenerationContentionTests(TestDatabase provider)
    : RegenerationProof(provider)
{
    [Fact]
    public async Task ScopeInitialization_OnEveryAttempt_RunsInAFreshScopeBeforeTheContextIsResolved()
    {
        var (connection, id) = await SeedAsync(Provider);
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
        await AssertCommittedAsync(Provider, connection, id, 16, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrencyFailure_FromAnotherContext_IsThrownWithoutRetry(bool duringSave)
    {
        var (connection, id) = await SeedAsync(Provider);
        async Task UnrelatedConflict()
        {
            await using var other = Open(Provider, connection);
            await using var transaction = await other.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(other);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            string replaced = Guid.NewGuid().ToString();
            await ExecuteAsync(
                Provider,
                connection,
                $"UPDATE {LedgerTable(Provider, "event_streams")} SET concurrency_stamp = '{replaced}'"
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
        await AssertCommittedAsync(Provider, connection, id);
    }

    [Fact]
    public async Task Cancellation_DuringTheRetryDelay_StartsNoNewAttempt()
    {
        var (connection, id) = await SeedAsync(Provider);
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
        await AssertCommittedAsync(Provider, connection, id, 16, 3);
    }

    [Fact]
    public async Task Regeneration_FirstAttemptLosesRace_WaitsTheRetryDelay()
    {
        var (connection, id) = await SeedAsync(Provider);
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => MoveAsync(connection, id),
        };
        await using var container = Services(connection, native).BuildServiceProvider();
        var clock = new TimerSignallingTimeProvider();
        var retryDelay = TimeSpan.FromHours(1);
        var operation = new AggregateRegenerator<Ledger, LedgerDatabase>(
            container.GetRequiredService<IServiceScopeFactory>(),
            clock
        ).RegenerateAsync(id, new() { MaxAttempts = 2, RetryDelay = retryDelay }, Token);
        Assert.Equal(
            retryDelay,
            await clock.TimerStarted.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Single(native.Contexts);

        clock.Advance(retryDelay);

        var result = await operation.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(AggregateRegenerationStatus.Conflict, result.Status);
        Assert.Equal(2, result.Attempts);
    }

    // The same lost race with and without a cleanup failure: only a clean attempt is retried.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostRace_WithOrWithoutACleanupFailure_IsRetriedOnlyWithoutOne(
        bool cleanupFails
    )
    {
        var (connection, id) = await SeedAsync(Provider);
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
        await AssertCommittedAsync(Provider, connection, id, 16, 3);
    }

    // The losing attempt ends without observing the token. Cancellation is still thrown, after a
    // cleanup whose own failure stays secondary.
    [Fact]
    public async Task Cancellation_BeforeAConflictOutcome_IsThrownInsteadOfIt()
    {
        var (connection, id) = await SeedAsync(Provider);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = () => MoveAsync(connection, id),
            AfterFailure = cancellation.Cancel,
        };
        var transactions = new TransactionObservation();
        var services = Services(connection, native, transactions);
        services.AddScoped<CleanupFailure>();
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
        Assert.Single(native.Contexts);
        Assert.Equal(0, transactions.Commits);
        AssertDisposed([captured!]);
        await AssertCommittedAsync(Provider, connection, id, 16, 3);
    }

    [Fact]
    public async Task Contention_OnEveryAttempt_ReturnsConflictWithNothingRepaired()
    {
        var (connection, id) = await SeedAsync(Provider);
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
        await AssertCommittedAsync(Provider, connection, id, 17, 4);
    }

    [Fact]
    public async Task LostInsertOfMissingState_WithTheDatabaseClassifier_IsRetriedAndCompletes()
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, DeleteStateSql(Provider));
        bool competed = false;
        string balances = LedgerTable(Provider, "balances");
        string insert =
            $"INSERT INTO {balances} (\"LedgerId\", \"Version\", \"RecordedAt\", \"State\") VALUES ('{id}', 1, {Provider.CurrentTimeSql}, '[]')";
        var native = new SaveObservation(Isolation)
        {
            // Another writer inserts the missing state first, so this attempt loses on its key.
            BeforeSave = async () =>
            {
                if (competed)
                    return;
                competed = true;
                await ExecuteAsync(Provider, connection, insert);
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
                    UniqueViolations = new DatabaseUniqueViolations(Provider),
                },
                cancellationToken: Token
            );

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(2, result.Attempts);
        await AssertCommittedAsync(Provider, connection, id);
    }

    // Advancing before the delay's timer exists would leave it waiting.
    private sealed class TimerSignallingTimeProvider : FakeTimeProvider
    {
        private readonly TaskCompletionSource<TimeSpan> started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        // The due time of the first timer.
        public Task<TimeSpan> TimerStarted => started.Task;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            started.TrySetResult(dueTime);
            return timer;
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

    private async Task MoveAsync(string connection, Guid id)
    {
        await using var database = Open(Provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private sealed class ScopeState
    {
        internal bool Initialized { get; set; }
    }
}
