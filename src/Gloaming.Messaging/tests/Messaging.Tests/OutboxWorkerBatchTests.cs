using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// The outbox worker's batch size: which operation of the dispatcher it calls, when the next attempt
// starts after a batch, and what it logs about a batch that was not confirmed.
public sealed class OutboxWorkerBatchTests
{
    private const string Secret = "secret-4111";

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A recorded failure of one message is found work, so the next attempt follows at once.
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task Worker_WithoutALargerBatchSize_DispatchesOneMessageAtATime(int? batchSize)
    {
        var dispatcher = new Dispatcher { Single = [OutboxDispatchResult.FailureRecorded] };

        await RunAsync(dispatcher, batchSize, async clock =>
            Assert.Equal(Idle, await NextDelayAsync(clock))
        );

        Assert.Equal([null, null], dispatcher.Calls);
    }

    [Theory]
    [InlineData(2, 0, 0, 2, false)]
    [InlineData(1, 1, 0, 2, false)]
    [InlineData(0, 0, 2, 2, false)]
    [InlineData(0, 0, 0, 1, false)]
    [InlineData(0, 2, 0, 1, true)]
    [InlineData(0, 1, 1, 1, true)]
    public async Task NextAttempt_AfterABatch_WaitsAsItsOutcomesSay(
        int published,
        int failuresRecorded,
        int claimsLost,
        int callsBeforeTheWait,
        bool failed
    )
    {
        var dispatcher = new Dispatcher
        {
            Batches = [new(published, failuresRecorded, claimsLost)],
        };

        await RunAsync(dispatcher, 25, async clock =>
        {
            Assert.Equal(failed ? Failure : Idle, await NextDelayAsync(clock));
            Assert.Equal(Enumerable.Repeat<int?>(25, callsBeforeTheWait), dispatcher.Calls);
        });
    }

    [Fact]
    public async Task UnconfirmedBatch_OfManyMessages_IsOneEntryForCompletionsAndOneForFailureRecords()
    {
        OutboxCompletionException[] completions =
        [
            .. Enumerable
                .Range(0, 12)
                .Select(_ => new OutboxCompletionException(Guid.NewGuid(), new TimeoutException())),
        ];
        OutboxFailureAccountingException[] accountings =
        [
            .. Enumerable
                .Range(0, 11)
                .Select(_ => new OutboxFailureAccountingException(
                    Guid.NewGuid(),
                    new IOException(),
                    new TimeoutException()
                )),
        ];

        var entries = await LogAsync(new(new(0, 0, 0), completions, accountings));

        Assert.Collection(
            entries,
            entry => AssertNames(entry, completions[0], completions.Select(one => one.MessageId)),
            entry => AssertNames(entry, accountings[0], accountings.Select(one => one.MessageId))
        );
    }

    // The batch's own text leaves the error of an unreadable envelope out, and the entry must too.
    [Fact]
    public async Task UnconfirmedBatch_WhoseFirstEnvelopeIsUnreadable_IsLoggedWithoutItsError()
    {
        var accounting = new OutboxFailureAccountingException(
            Guid.NewGuid(),
            new InvalidDataException(Secret),
            new TimeoutException("accounting refused"),
            retainedEnvelopeUnreadable: true
        );

        var entry = Assert.Single(await LogAsync(new(new(0, 0, 0), [], [accounting])));

        Assert.Equal(LogLevel.Critical, entry.Level);
        Assert.Same(accounting.AccountingFailure, entry.Exception);
        string logged = string.Join(
            '\n',
            [
                entry.Message,
                .. entry.Values.Values.Select(value => value?.ToString()),
                entry.Exception?.ToString(),
            ]
        );
        Assert.DoesNotContain(Secret, logged, StringComparison.Ordinal);
    }

    // The logger throws on every entry, and its own exception follows each one that it threw at.
    // Reaching the failure delay shows that the worker goes on.
    [Fact]
    public async Task UnconfirmedBatch_WhoseLoggerThrows_StillWritesBothEntries()
    {
        var completion = new OutboxCompletionException(Guid.NewGuid(), new TimeoutException());
        var accounting = new OutboxFailureAccountingException(
            Guid.NewGuid(),
            new IOException(),
            new TimeoutException()
        );
        var fault = new InvalidOperationException("logger");

        var entries = await LogAsync(new(new(0, 0, 0), [completion], [accounting]), fault);

        Assert.Equal(
            [completion, fault, accounting, fault],
            entries.Select(entry => entry.Exception!)
        );
    }

    // A logger can throw the exception that it was given. That is the logger's fault, not a second
    // unconfirmed outcome.
    [Fact]
    public async Task LoggerFault_OfAnUnconfirmedOutcomesType_IsLoggedAsAnError()
    {
        var completion = new OutboxCompletionException(Guid.NewGuid(), new TimeoutException());

        var entries = await LogAsync(new(new(0, 0, 0), [completion], []), completion);

        Assert.Equal(
            [(LogLevel.Critical, completion), (LogLevel.Error, completion)],
            entries.Select(entry => (entry.Level, entry.Exception!))
        );
    }

    private static void AssertNames(LogEntry entry, Exception first, IEnumerable<Guid> messageIds)
    {
        Guid[] all = [.. messageIds];
        Assert.Equal(LogLevel.Critical, entry.Level);
        Assert.Same(first, entry.Exception);
        Assert.Equal(all.Length, entry.Values["MessageCount"]);
        Assert.Equal(string.Join(", ", all.Take(10)), entry.Values["MessageIds"]);
    }

    // Runs a worker over one unconfirmed batch until it waits, and returns what it logged.
    private static async Task<LogEntry[]> LogAsync(
        OutboxBatchNotConfirmedException unconfirmed,
        Exception? loggerFault = null
    )
    {
        using var logs = new RecordingLogs { Fault = loggerFault };
        await RunAsync(
            new() { Unconfirmed = unconfirmed },
            25,
            async clock => Assert.Equal(Failure, await NextDelayAsync(clock)),
            logs
        );

        return logs.Alerts();
    }

    private static Task<TimeSpan> NextDelayAsync(TimerSignallingTimeProvider clock) =>
        clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token);

    private static async Task RunAsync(
        Dispatcher dispatcher,
        int? batchSize,
        Func<TimerSignallingTimeProvider, Task> observe,
        RecordingLogs? logs = null
    )
    {
        var clock = new TimerSignallingTimeProvider();
        var polling = new WorkerPollingOptions { IdleDelay = Idle, FailureDelay = Failure };
        var services = new ServiceCollection();
        services.AddLogging();
        logs?.Install(services);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IOutboxDispatcher<Store>>(dispatcher);
        services.AddSingleton<IOutboxConnectionSource<Store>, Source>();
        if (batchSize is { } size)
            services.AddOutboxWorker<Store>(polling, size);
        else
            services.AddOutboxWorker<Store>(polling);

        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);
        try
        {
            await observe(clock);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }
    }

    private sealed class Store;

    // Returns the outcomes it is given, one for each call, and then finds nothing.
    private sealed class Dispatcher : IOutboxDispatcher<Store>
    {
        public OutboxDispatchResult[] Single { get; init; } = [];
        public OutboxBatchResult[] Batches { get; init; } = [];
        public OutboxBatchNotConfirmedException? Unconfirmed { get; init; }

        // The batch size of each call, or null for a call that dispatches one message.
        public List<int?> Calls { get; } = [];

        public Task<OutboxDispatchResult> DispatchNextAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        )
        {
            Calls.Add(null);
            return Task.FromResult(
                Calls.Count <= Single.Length ? Single[Calls.Count - 1] : OutboxDispatchResult.NoWork
            );
        }

        public Task<OutboxBatchResult> DispatchBatchAsync(
            DbConnection connection,
            int batchSize,
            CancellationToken cancellationToken
        )
        {
            Calls.Add(batchSize);
            if (Unconfirmed is not null)
                return Task.FromException<OutboxBatchResult>(Unconfirmed);

            return Task.FromResult(
                Calls.Count <= Batches.Length ? Batches[Calls.Count - 1] : new(0, 0, 0)
            );
        }
    }

    private sealed class Source : IOutboxConnectionSource<Store>
    {
        public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<DbConnection>(new UnusedConnection());
    }
}
