using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The hosted worker with a batch size above 1 and an EF handler: each delivery has a context of its
// own, which joins the transaction that the step's context began, through each database's EF
// provider and driver.
public abstract class EfInboxWorkerBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
{
    private const string Subscription = "notes";

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);

    // The refused delivery saved its note before it failed. The worker waits once it has met that
    // delivery alone, or finds nothing.
    [Fact]
    public async Task Deliveries_OfOneStepWithAContextEach_CommitTogetherWithoutTheRefusedOne()
    {
        var connection = await Database();
        var clock = new TimerSignallingTimeProvider();
        var calls = new Calls();
        await using var provider = Host(
            clock,
            calls,
            options => Provider.Use(options, connection),
            batchSize: 10
        );
        foreach (var name in new[] { "notes.kept", "notes.refused", "notes.kept" })
            await ReceiveAsync(connection, name);

        var worker = provider.GetRequiredService<IHostedService>();
        await RunUntilItWaitsAsync(worker, clock);

        // The step's context begins and commits. The three of the deliveries only use its
        // transaction.
        var step = calls.Handled.Take(3).ToArray();
        Assert.Equal(3, step.Select(call => call.Context).Distinct().Count());
        Assert.All(step, call => Assert.Equal((1, 0), (call.Begun, call.Committed)));
        Assert.DoesNotContain(calls.Beginners, context =>
            step.Any(call => call.Context == context)
        );

        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));
        Assert.Equal(2, await Outgoing(observer));
        Assert.Equal(
            2,
            await Incoming(
                observer,
                "message_name = 'notes.kept' AND processed_at IS NOT NULL AND failure_count = 0"
            )
        );
        Assert.Equal(
            1,
            await Incoming(
                observer,
                "message_name = 'notes.refused' AND processed_at IS NULL AND failure_count > 0"
            )
        );
    }

    // EF refuses the handler's save in a transaction that was begun outside such a strategy, which
    // would be recorded as a failure of the delivery in every attempt.
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Worker_OverAContextWithARetryingStrategy_IsRefusedAtStartupAndChargesNoDelivery(
        int batchSize
    )
    {
        var connection = await Database();
        var calls = new Calls();
        await using var provider = Host(
            new TimerSignallingTimeProvider(),
            calls,
            options => Harness.SetRetries(Provider.Use(options, connection), maxRetryCount: 3),
            batchSize
        );
        await ReceiveAsync(connection, "notes.kept");

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<IHostedService>().StartAsync(Token)
        );

        Assert.Contains(nameof(WorkflowDatabase), refusal.Message);
        Assert.Contains("EnableRetryOnFailure", refusal.Message);
        Assert.Empty(calls.Beginners);
        await using var observer = Context(connection);
        Assert.Equal(1, await Incoming(observer, "processed_at IS NULL AND failure_count = 0"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Worker_OverAContextWithAStrategyThatNeverRetries_ProcessesTheDelivery(
        int batchSize
    )
    {
        var connection = await Database();
        var clock = new TimerSignallingTimeProvider();
        await using var provider = Host(
            clock,
            new Calls(),
            options => Harness.SetRetries(Provider.Use(options, connection), maxRetryCount: 0),
            batchSize
        );
        await ReceiveAsync(connection, "notes.kept");

        await RunUntilItWaitsAsync(provider.GetRequiredService<IHostedService>(), clock);

        await using var observer = Context(connection);
        Assert.Equal(1, await observer.Set<Note>().CountAsync(Token));
        Assert.Equal(1, await Incoming(observer, "processed_at IS NOT NULL AND failure_count = 0"));
    }

    private ServiceProvider Host(
        TimeProvider clock,
        Calls calls,
        Action<DbContextOptionsBuilder> configure,
        int batchSize
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddSingleton(calls);
        services.AddDbContext<WorkflowDatabase>(options =>
        {
            configure(options);
            options.AddInterceptors(calls);
        });
        Harness.AddMessaging<WorkflowDatabase>(services);
        services.AddInboxHandler<WorkflowDatabase, NoteHandler>(Subscription);
        services.AddEfInboxTransactionSource<WorkflowDatabase>();
        services.AddInboxWorker<WorkflowDatabase>(
            Subscription,
            new() { IdleDelay = Idle, FailureDelay = Failure },
            batchSize
        );
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task RunUntilItWaitsAsync(
        IHostedService worker,
        TimerSignallingTimeProvider clock
    )
    {
        await worker.StartAsync(Token);
        try
        {
            await clock
                .TimerStartedAsync([Idle, Failure], Token)
                .WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
    }

    private async Task ReceiveAsync(string connection, string name)
    {
        var services = Harness.AddMessaging<WorkflowDatabase>(new ServiceCollection());
        services.AddDbContext<WorkflowDatabase>(options => Provider.Use(options, connection));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.ReceiveAsync<WorkflowDatabase>(
            Subscription,
            new(Guid.NewGuid(), "orders", name, 1, JsonElement.Parse("{}")),
            Token
        );
    }

    private sealed record Call(DbContextId Context, int Begun, int Committed);

    // What EF reports of the transactions, and which context each delivery was handled with.
    private sealed class Calls : DbTransactionInterceptor
    {
        private int _committed;

        public ConcurrentQueue<DbContextId> Beginners { get; } = [];

        public ConcurrentQueue<Call> Handled { get; } = [];

        public void Handle(DbContext database) =>
            Handled.Enqueue(new(database.ContextId, Beginners.Count, _committed));

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            Beginners.Enqueue(eventData.Context!.ContextId);
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _committed);
            return Task.CompletedTask;
        }
    }

    private sealed class NoteHandler(
        WorkflowDatabase database,
        IOutbox<WorkflowDatabase> outbox,
        Calls calls
    ) : EfInboxHandler<WorkflowDatabase>(database)
    {
        protected override async Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            calls.Handle(Database);
            Database.Add(new Note(Guid.NewGuid()));
            await outbox.EnqueueAsync(
                transaction,
                new(Guid.NewGuid(), "replies", "orders.noted", 1, JsonElement.Parse("{}")),
                cancellationToken
            );
            if (message.MessageName != "notes.refused")
                return;

            await Database.SaveChangesAsync(cancellationToken);
            throw new IOException("refused after its save");
        }
    }
}
