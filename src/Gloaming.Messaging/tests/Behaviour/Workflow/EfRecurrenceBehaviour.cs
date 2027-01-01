using System.Collections.Concurrent;
using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A module on EF Core that saves its own row and plans its recurring work in one transaction of its
// context, through each database's EF provider, and the hosted workers that plan and release it.
public abstract class EfRecurrenceBehaviour(
    TestDatabase provider,
    StorageTable outboxTable,
    StorageTable dueIntentTable,
    StorageTable recurringIntentTable
) : EfSchedulingSuite(provider)
{
    // Planning at Due passes over the occurrence at that instant and stages the next one.
    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    private const int BatchSize = 5;
    private const int Meetings = 10;

    // The passed occurrences of each of the two generations, which outlast the batches that begin
    // together, so neither worker finds the backlog drained by the other.
    private const int Passed = 2 * Meetings * BatchSize;

    protected abstract IDueIntents<WorkflowDatabase> DueIntents { get; }

    protected abstract IRecurringIntents<WorkflowDatabase> Recurrence { get; }

    // The store writes at once on the context's transaction, so it needs no save, and a save that
    // fails after it takes its rows back with it: the same change then does the same again, and
    // plans the same message ID.
    [Fact]
    public async Task RecurrenceWrites_BesideASave_LastOnlyWhenTheSaveSucceeds()
    {
        string connection = await DatabaseAsync();
        var existing = Guid.NewGuid();
        var generation = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await SaveAsync(connection, existing, _ => Task.CompletedTask);

        List<Guid> planned = [];
        await SaveFailsAsync(connection, existing, ChangeAsync);
        await AssertRowsAsync(dueIntents: 0, recurring: 0);
        await SaveAsync(connection, Guid.NewGuid(), ChangeAsync);
        await AssertRowsAsync(dueIntents: 1, recurring: 1);

        Assert.Equal(2, planned.Count);
        Assert.Equal(planned[0], planned[1]);
        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));

        async Task AssertRowsAsync(int dueIntents, int recurring)
        {
            await using var read = Context(connection);
            Assert.Equal(dueIntents, await CountAsync(read, dueIntentTable));
            Assert.Equal(recurring, await CountAsync(read, recurringIntentTable));
        }

        async Task ChangeAsync(DbTransaction transaction)
        {
            await Recurrence.RegisterAsync(
                transaction,
                generation,
                Hourly,
                MissedOccurrences.Skip,
                Token
            );
            Assert.Equal(
                new(1, 0, false),
                await Recurrence.PlanAsync(
                    transaction,
                    generation,
                    Hourly,
                    MissedOccurrences.Skip,
                    Due,
                    10,
                    new EnvelopeFactory(occurrence =>
                    {
                        planned.Add(occurrence.MessageId);
                        return Reminder(occurrence.MessageId);
                    }),
                    Token
                )
            );
        }
    }

    // Both hosts take the same generation at the same moment, each time. A deadlock, a busy database or
    // an occurrence that is already staged would be a logged failure.
    [Fact]
    public async Task Workers_OfTwoHosts_PlanEachOccurrenceOnceWithoutAFailure()
    {
        string connection = await DatabaseAsync();
        var keys = await RegisterAsync(connection);
        using var logs = new RecordingLogs();
        using var meeting = new Meeting(Meetings);
        var first = new ConcurrentQueue<RecurringOccurrence>();
        var second = new ConcurrentQueue<RecurringOccurrence>();
        await using var firstHost = Host(connection, logs, meeting, keys, first);
        await using var secondHost = Host(connection, logs, meeting, keys, second);

        await RunUntilAsync(
            [firstHost, secondHost],
            connection,
            (dueIntentTable, keys.Length * (Passed + 1))
        );

        Assert.Empty(logs.Alerts());
        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
        AssertEachOnce(first.Concat(second), keys.Length);
    }

    // The planner and the releaser begin their first transactions together. Every passed occurrence
    // reaches the outbox, and the next one of each generation stays pending.
    [Fact]
    public async Task Planner_BesideADueIntentWorker_HasEachPassedOccurrenceReleasedOnce()
    {
        string connection = await DatabaseAsync();
        var keys = await RegisterAsync(connection);
        using var logs = new RecordingLogs();
        using var meeting = new Meeting(Meetings);
        var planned = new ConcurrentQueue<RecurringOccurrence>();
        await using var host = Host(connection, logs, meeting, keys, planned, releases: true);

        // The planning that stages the last passed occurrences leaves the next one to another, and the
        // outbox can be full before that.
        await RunUntilAsync(
            [host],
            connection,
            (outboxTable, keys.Length * Passed),
            (dueIntentTable, keys.Length * (Passed + 1))
        );

        Assert.Empty(logs.Alerts());
        AssertEachOnce(planned, keys.Length);
        await using var observer = Context(connection);
        Assert.Equal(keys.Length * Passed, await CountAsync(observer, outboxTable));
        Assert.Equal(keys.Length * (Passed + 1), await CountAsync(observer, dueIntentTable));
    }

    // The inbox worker refuses such a context. This one runs no query or save of it.
    [Fact]
    public async Task Worker_OverAContextWithARetryingStrategy_PlansTheNextOccurrence()
    {
        string connection = await DatabaseAsync();
        var key = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await SaveAsync(connection, Guid.NewGuid(), transaction =>
            Recurrence.RegisterAsync(transaction, key, Hourly, MissedOccurrences.Skip, Token)
        );

        await RunOverRetriesAsync(connection, (services, polling) =>
        {
            services.AddSingleton(Recurrence);
            services.AddRecurringGenerations<WorkflowDatabase>([
                new(
                    key,
                    Hourly,
                    MissedOccurrences.Skip,
                    new EnvelopeFactory(occurrence => Reminder(occurrence.MessageId))
                ),
            ]);
            services.AddRecurringIntentWorker<WorkflowDatabase>(polling);
        });

        await using var observer = Context(connection);
        Assert.Equal(1, await CountAsync(observer, dueIntentTable));
    }

    private async Task<RecurringIntentKey[]> RegisterAsync(string connection)
    {
        RecurringIntentKey[] keys =
        [
            new(Scope, Guid.NewGuid(), Guid.NewGuid()),
            new(Scope, Guid.NewGuid(), Guid.NewGuid()),
        ];
        await SaveAsync(connection, Guid.NewGuid(), async transaction =>
        {
            foreach (var key in keys)
                await Recurrence.RegisterAsync(
                    transaction,
                    key,
                    Hourly,
                    MissedOccurrences.CatchUp(BatchSize),
                    Token
                );
        });
        return keys;
    }

    private ServiceProvider Host(
        string connection,
        RecordingLogs logs,
        Meeting meeting,
        IEnumerable<RecurringIntentKey> keys,
        ConcurrentQueue<RecurringOccurrence> planned,
        bool releases = false
    )
    {
        var envelopes = new EnvelopeFactory(occurrence =>
        {
            planned.Enqueue(occurrence);
            return Reminder(occurrence.MessageId);
        });
        var polling = new WorkerPollingOptions { IdleDelay = TimeSpan.FromMilliseconds(20) };
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddSingleton<TimeProvider>(new FixedNow(Due.AddHours(Passed + 0.5)));
        services.AddDbContext<WorkflowDatabase>(options => Use(options, connection));
        services.AddSingleton(meeting);
        services.AddScoped<EfInboxTransactionSource<WorkflowDatabase>>();
        services.AddScoped<IInboxTransactionSource<WorkflowDatabase>, MeetingSource>();
        services.AddSingleton(Recurrence);
        services.AddRecurringGenerations<WorkflowDatabase>(
            keys.Select(key => new RecurringGeneration(
                key,
                Hourly,
                MissedOccurrences.CatchUp(BatchSize),
                envelopes
            ))
        );
        services.AddRecurringIntentWorker<WorkflowDatabase>(polling, BatchSize);
        if (releases)
        {
            services.AddSingleton(DueIntents);
            services.AddDueIntentScopes<WorkflowDatabase>([Scope]);
            services.AddDueIntentWorker<WorkflowDatabase>(polling, BatchSize);
        }

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private async Task RunUntilAsync(
        IEnumerable<ServiceProvider> hosts,
        string connection,
        params (StorageTable Table, int Rows)[] expected
    )
    {
        IHostedService[] workers =
        [
            .. hosts.SelectMany(host => host.GetServices<IHostedService>()),
        ];
        await Task.WhenAll(workers.Select(worker => worker.StartAsync(Token)));
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
            bounded.CancelAfter(TimeSpan.FromSeconds(60));
            await using var observer = Context(connection);
            foreach (var (table, rows) in expected)
                while (await CountAsync(observer, table) < rows)
                    await Task.Delay(50, bounded.Token);
        }
        finally
        {
            await Task.WhenAll(workers.Select(worker => worker.StopAsync(Token)));
        }
    }

    // Every hour up to the one after the host's instant, for each generation.
    private static void AssertEachOnce(IEnumerable<RecurringOccurrence> planned, int generations)
    {
        RecurringOccurrence[] occurrences = [.. planned];
        Assert.Equal(
            Enumerable
                .Range(1, Passed + 1)
                .SelectMany(hour => Enumerable.Repeat(Due.AddHours(hour), generations)),
            occurrences.Select(occurrence => occurrence.DueAt).Order()
        );
        Assert.Distinct(occurrences.Select(occurrence => occurrence.MessageId));
    }

    // The instant stands still, and the workers' delays pass as usual.
    private sealed class FixedNow(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
