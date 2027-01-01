using System.Collections;
using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// How the worker goes round the scopes of one store: one batch of one scope in each transaction. The
// store is in memory, and the clock stands still while the worker runs.
public sealed class DueIntentWorkerTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backlog_OfSeveralScopes_IsDrainedInTurnsBeforeTheIdleDelay()
    {
        var store = new MemoryStore { Due = { ["a"] = 5, ["b"] = 1 } };
        await using var host = new Running(store, services =>
            services.AddDueIntentScopes<Store>(["a", "b"])
        );

        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal(
            [("a", 2), ("b", 1), ("a", 2), ("b", 0), ("a", 1), ("b", 0), ("a", 0), ("b", 0)],
            store.Committed
        );
        Assert.Empty(host.Logs.Alerts());
    }

    [Fact]
    public async Task Work_DueAfterAnIdleRound_IsReleasedOnceTheIdleDelayHasPassed()
    {
        var store = new MemoryStore();
        await using var host = new Running(store, services =>
            services.AddDueIntentScopes<Store>(["a"])
        );
        Assert.Equal(Idle, await host.DelayAsync());
        store.Due["a"] = 1;

        host.Clock.Advance(Idle);
        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal([("a", 0), ("a", 1), ("a", 0)], store.Committed);
    }

    // The broken scope comes first and fails in every round.
    [Theory]
    [InlineData("release")]
    [InlineData("commit")]
    public async Task Scope_WhoseBatchFails_IsLoggedAndHoldsBackNoOtherScope(string failing)
    {
        var store = new MemoryStore { Due = { ["broken"] = 1, ["sound"] = 3 }, Failing = failing };
        await using var host = new Running(store, services =>
            services.AddDueIntentScopes<Store>(["broken", "sound"])
        );

        Assert.Equal(Failure, await host.DelayAsync());
        var alert = Assert.Single(host.Logs.Alerts());
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Same(store.Fault, alert.Exception);
        Assert.Equal("broken", alert.Values["ScopeKey"]);
        Assert.Equal(1, store.RolledBack);
        Assert.Empty(store.Committed);

        host.Clock.Advance(Failure);
        Assert.Equal(Failure, await host.DelayAsync());

        Assert.Equal([("sound", 2)], store.Committed);
        Assert.Equal(2, host.Logs.Alerts().Length);

        store.Failing = null;
        host.Clock.Advance(Failure);
        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal(0, store.Due["broken"]);
        Assert.Equal(0, store.Due["sound"]);
    }

    [Fact]
    public async Task Scopes_ThatTheSourceChanges_CountFromTheNextRound()
    {
        var store = new MemoryStore { Due = { ["a"] = 1, ["b"] = 1 } };
        var source = new ChangingScopes { Scopes = [] };
        await using var host = new Running(store, services =>
            services.AddSingleton<IDueIntentScopeSource<Store>>(source)
        );
        Assert.Equal(Idle, await host.DelayAsync());
        Assert.Empty(store.Committed);

        source.Scopes = ["b"];
        host.Clock.Advance(Idle);
        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal([("b", 1), ("b", 0)], store.Committed);
    }

    [Fact]
    public async Task Scopes_ThatCannotBeListed_AreAskedForAgainAfterTheFailureDelay()
    {
        var store = new MemoryStore { Due = { ["a"] = 1 } };
        var source = new ChangingScopes { Fault = new IOException("no list") };
        await using var host = new Running(store, services =>
            services.AddSingleton<IDueIntentScopeSource<Store>>(source)
        );
        Assert.Equal(Failure, await host.DelayAsync());
        var alert = Assert.Single(host.Logs.Alerts());
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Same(source.Fault, alert.Exception);

        source.Fault = null;
        source.Scopes = ["a"];
        host.Clock.Advance(Failure);
        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal([("a", 1), ("a", 0)], store.Committed);
    }

    // The listing breaks after its first key. The source is asked again before anything is released, so
    // a scope that it no longer lists isn't.
    [Fact]
    public async Task Scopes_WhoseListingBreaksPartway_AreListedAgainBeforeARelease()
    {
        var store = new MemoryStore { Due = { ["a"] = 1, ["b"] = 1 } };
        var fault = new IOException("list broken");
        var source = new ChangingScopes { Scopes = new BrokenList("a", fault) };
        await using var host = new Running(store, services =>
            services.AddSingleton<IDueIntentScopeSource<Store>>(source)
        );
        Assert.Equal(Failure, await host.DelayAsync());
        Assert.Same(fault, Assert.Single(host.Logs.Alerts()).Exception);

        source.Scopes = ["b"];
        host.Clock.Advance(Failure);
        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal([("b", 1), ("b", 0)], store.Committed);
    }

    [Fact]
    public async Task Scope_ListedTwice_HasOneTurnInEachRoundAtItsFirstPlace()
    {
        var store = new MemoryStore { Due = { ["a"] = 3 } };
        await using var host = new Running(store, services =>
            services.AddDueIntentScopes<Store>(["a", "b", "a"])
        );

        Assert.Equal(Idle, await host.DelayAsync());

        Assert.Equal([("a", 2), ("b", 0), ("a", 1), ("b", 0), ("a", 0), ("b", 0)], store.Committed);
    }

    // Task.Delay cuts such a delay to zero and starts no timer, so the loop would spin. The first timer
    // starts after the batches that found work: those follow each other without one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delay_BelowAMillisecond_IsWaitedAsOneMillisecond(bool failing)
    {
        var shortest = TimeSpan.FromMilliseconds(1);
        var below = TimeSpan.FromTicks(1);
        var store = new MemoryStore
        {
            Due = { ["sound"] = 3, ["broken"] = 1 },
            Failing = failing ? "release" : null,
        };
        await using var host = new Running(
            store,
            services =>
                services.AddDueIntentScopes<Store>(failing ? ["sound", "broken"] : ["sound"]),
            polling: failing
                ? new() { IdleDelay = Idle, FailureDelay = below }
                : new() { IdleDelay = below, FailureDelay = Failure }
        );

        Assert.Equal(shortest, await host.DelayAsync([shortest, Idle, Failure]));

        Assert.Equal(
            failing ? [("sound", 2)] : [("sound", 2), ("sound", 1), ("sound", 0)],
            store.Committed
        );
    }

    // The store refuses a finer cutoff, and a real clock nearly always has one.
    [Fact]
    public async Task Cutoff_OfAClockFinerThanAMicrosecond_IsTheWholeMicrosecondBefore()
    {
        var store = new MemoryStore();
        var clock = new TimerSignallingTimeProvider();
        var whole = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero).AddMicroseconds(123_456);
        clock.SetUtcNow(whole.AddTicks(7));
        await using var host = new Running(
            store,
            services => services.AddDueIntentScopes<Store>(["a"]),
            clock
        );

        await host.DelayAsync();

        Assert.Equal(whole, Assert.Single(store.Cutoffs));
    }

    [Theory]
    [InlineData(typeof(IDueIntentScopeSource<Store>))]
    [InlineData(typeof(IDueIntents<Store>))]
    [InlineData(typeof(IInboxTransactionSource<Store>))]
    public async Task Service_ThatIsNotRegistered_FailsTheStart(Type missing)
    {
        var services = Services(new MemoryStore(), new TimerSignallingTimeProvider());
        services.AddLogging().AddDueIntentScopes<Store>(["a"]);
        services.Remove(Assert.Single(services, item => item.ServiceType == missing));
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.StartAsync(Token)
        );

        Assert.Contains(missing.Name, refusal.Message);
        Assert.Null(Assert.IsAssignableFrom<BackgroundService>(worker).ExecuteTask);
    }

    private static ServiceCollection Services(
        MemoryStore store,
        TimeProvider clock,
        WorkerPollingOptions? polling = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddSingleton<IDueIntents<Store>>(store);
        services.AddSingleton<IInboxTransactionSource<Store>>(store);
        services.AddDueIntentWorker<Store>(
            polling ?? new() { IdleDelay = Idle, FailureDelay = Failure },
            batchSize: 2
        );
        return services;
    }

    private sealed class Store;

    // A worker that starts with its first delay and is stopped at the end of the test.
    private sealed class Running : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly BackgroundService _worker;
        private bool _started;

        public Running(
            MemoryStore store,
            Action<IServiceCollection> registerScopes,
            TimerSignallingTimeProvider? clock = null,
            WorkerPollingOptions? polling = null
        )
        {
            Clock = clock ?? new();
            var services = Services(store, Clock, polling);
            Logs.Install(services);
            registerScopes(services);
            _provider = services.BuildServiceProvider(validateScopes: true);
            _worker = (BackgroundService)_provider.GetRequiredService<IHostedService>();
        }

        public TimerSignallingTimeProvider Clock { get; }

        public RecordingLogs Logs { get; } = new();

        // The next delay that the worker waits.
        public Task<TimeSpan> DelayAsync() => DelayAsync([Idle, Failure]);

        // The next delay that is one of these.
        public async Task<TimeSpan> DelayAsync(IReadOnlyCollection<TimeSpan> delays)
        {
            if (!_started)
                await _worker.StartAsync(Token);

            _started = true;
            return await Clock.TimerStartedAsync(delays, Token).WaitAsync(Patience, Token);
        }

        public async ValueTask DisposeAsync()
        {
            await _worker.StopAsync(Token).WaitAsync(Patience, Token);
            await _provider.DisposeAsync();
            Logs.Dispose();
        }
    }

    private sealed class ChangingScopes : IDueIntentScopeSource<Store>
    {
        public IReadOnlyList<string> Scopes { get; set; } = [];

        public Exception? Fault { get; set; }

        public Task<IReadOnlyList<string>> ListScopesAsync(CancellationToken cancellationToken) =>
            Fault is null ? Task.FromResult(Scopes) : throw Fault;
    }

    private sealed class BrokenList(string first, Exception fault) : IReadOnlyList<string>
    {
        public int Count => 2;

        public string this[int index] => index == 0 ? first : throw fault;

        public IEnumerator<string> GetEnumerator()
        {
            yield return first;
            throw fault;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Counts what is due in each scope. A release counts only once its transaction commits. The scope
    // "broken" fails in the step that the test names.
    private sealed class MemoryStore : IDueIntents<Store>, IInboxTransactionSource<Store>
    {
        private (string Scope, int Count)? _open;

        public Dictionary<string, int> Due { get; } = [];

        public List<(string Scope, int Count)> Committed { get; } = [];

        public List<DateTimeOffset> Cutoffs { get; } = [];

        public int RolledBack { get; private set; }

        public string? Failing { get; set; }

        public IOException Fault { get; } = new("broken");

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IInboxTransaction>(new MemoryTransaction(this));

        public Task<IReadOnlyList<Guid>> ReleaseAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset cutoff,
            int maxCount,
            CancellationToken cancellationToken
        )
        {
            // One release in each transaction.
            Assert.Null(_open);
            Cutoffs.Add(cutoff);
            int count = Math.Min(maxCount, Due.GetValueOrDefault(scopeKey));
            _open = (scopeKey, count);
            if (Failing == "release" && scopeKey == "broken")
                throw Fault;

            return Task.FromResult<IReadOnlyList<Guid>>([
                .. Enumerable.Range(0, count).Select(_ => Guid.NewGuid()),
            ]);
        }

        public Task StageAsync(
            DbTransaction transaction,
            DueIntentKey key,
            DateTimeOffset dueAt,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<DueIntentSuppression> SuppressAsync(
            DbTransaction transaction,
            DueIntentKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<DueIntentBatchSuppression> SuppressPendingAsync(
            DbTransaction transaction,
            string scopeKey,
            Guid scheduleId,
            int maxCount,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        private sealed class MemoryTransaction(MemoryStore store) : IInboxTransaction
        {
            public DbTransaction Transaction => null!;

            public Task CommitAsync()
            {
                var (scope, count) = store._open!.Value;
                if (store.Failing == "commit" && scope == "broken")
                    throw store.Fault;

                store.Due[scope] = store.Due.GetValueOrDefault(scope) - count;
                store.Committed.Add((scope, count));
                store._open = null;
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                if (store._open is not null)
                    store.RolledBack++;

                store._open = null;
                return ValueTask.CompletedTask;
            }
        }
    }
}
