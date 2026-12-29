using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What an EF handler tracks is saved with its delivery, through each database's EF provider, and
// not at all once the delivery's transaction has ended. An ended transaction looks different on
// each driver: Npgsql keeps its connection, SqlClient and Microsoft.Data.Sqlite clear it.
public abstract class EfInboxHandlerBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
{
    private const string Subscription = "notes";

    // The attempts fail after a save of the handler's own, in the save of the base class and in the
    // completion. Each takes the note and the reply back, and the last attempt keeps both.
    [Fact]
    public async Task TrackedChanges_OfAnEfHandler_LastOnlyWithTheProcessedDelivery()
    {
        var connection = await Database();
        var script = new HandlerScript();
        await using var provider = Handling(connection, script);
        await ReceiveAsync(provider);

        script.BeforeReturning = async (database, _) =>
        {
            await database.SaveChangesAsync(Token);
            throw new IOException("The handler failed after its own save.");
        };
        await AssertFailedAttemptAsync(1);
        script.BeforeReturning = null;

        await RunAsync(Provider.RejectInsertsSql("operations", "notes", "reject_notes"));
        await AssertFailedAttemptAsync(2);
        await RunAsync(Provider.AllowInsertsSql("operations", "notes", "reject_notes"));

        var (schema, table) = (Harness.Inbox.Schema, Harness.Inbox.Name);
        await RunAsync(
            Provider.AddCheckSql(schema, table, "reject_completion", row =>
                $"{row}processed_at IS NULL"
            )
        );
        await AssertFailedAttemptAsync(3);
        await RunAsync(Provider.DropCheckSql(schema, table, "reject_completion"));

        Assert.Equal(new InboxProcessingResult(1, 0), await ProcessAsync(provider));
        Assert.Equal(new InboxProcessingResult(0, 0), await ProcessAsync(provider));
        await using var observer = Context(connection);
        Assert.Equal(1, await observer.Set<Note>().CountAsync(Token));
        Assert.Equal(1, await Outgoing(observer));
        Assert.Equal(1, await Incoming(observer, "processed_at IS NOT NULL AND failure_count = 3"));

        async Task AssertFailedAttemptAsync(int failures)
        {
            Assert.Equal(new InboxProcessingResult(0, 1), await ProcessAsync(provider));
            await using var read = Context(connection);
            Assert.Equal(0, await read.Set<Note>().CountAsync(Token));
            Assert.Equal(0, await Outgoing(read));
            Assert.Equal(
                1,
                await Incoming(
                    read,
                    $"processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = {failures} AND failures_since_redrive = {failures} AND revision = {failures} AND last_failed_at IS NOT NULL AND last_failure_code = 'processing-failed'"
                )
            );
        }

        async Task RunAsync(string sql)
        {
            await using var database = Context(connection);
            await database.Database.ExecuteSqlRawAsync(sql, Token);
        }
    }

    // The save would run outside the transaction and commit on its own, again on every retry. What
    // the handler committed itself stays committed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrackedChanges_WhenTheHandlerEndedTheTransaction_AreNotSaved(bool commits)
    {
        var connection = await Database();
        int savesAfterTheEnd = 0;
        var script = new HandlerScript();
        await using var provider = Handling(connection, script);
        var message = await ReceiveAsync(provider);

        foreach (bool throughEf in new[] { true, false })
        {
            script.BeforeReturning = async (database, transaction) =>
            {
                await database.SaveChangesAsync(Token);
                if (throughEf && commits)
                    await database.Database.CommitTransactionAsync(Token);
                else if (throughEf)
                    await database.Database.RollbackTransactionAsync(Token);
                else if (commits)
                    await transaction.CommitAsync(Token);
                else
                    await transaction.RollbackAsync(Token);

                database.Add(new Note(Guid.NewGuid()));
                database.SavingChanges += (_, _) => savesAfterTheEnd++;
            };

            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                ProcessAsync(provider)
            );

            Assert.Equal(message, failure.MessageId);
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        }

        Assert.Equal(0, savesAfterTheEnd);
        await using var observer = Context(connection);
        Assert.Equal(commits ? 2 : 0, await observer.Set<Note>().CountAsync(Token));
        Assert.Equal(
            1,
            await Incoming(
                observer,
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0 AND revision = 0"
            )
        );
    }

    // Rollback must not depend on EF or the driver observing the token at the base class's save.
    [Fact]
    public async Task ProcessingStep_WhenAnEfHandlerReturnsAfterCancellation_RollsBackWithoutSavingAgain()
    {
        var connection = await Database();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        int savesAfterCancellation = 0;
        var script = new HandlerScript
        {
            BeforeReturning = async (database, _) =>
            {
                await database.SaveChangesAsync(Token);
                await cancellation.CancelAsync();
                database.SavingChanges += (_, _) => savesAfterCancellation++;
            },
        };
        await using var provider = Handling(connection, script);
        await ReceiveAsync(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessAsync(provider, cancellation.Token)
        );

        Assert.Equal(0, savesAfterCancellation);
        await using (var observer = Context(connection))
        {
            Assert.Equal(0, await observer.Set<Note>().CountAsync(Token));
            Assert.Equal(0, await Outgoing(observer));
            Assert.Equal(
                1,
                await Incoming(
                    observer,
                    "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0 AND revision = 0"
                )
            );
        }

        script.BeforeReturning = null;
        Assert.Equal(new InboxProcessingResult(1, 0), await ProcessAsync(provider));
        await using var recovered = Context(connection);
        Assert.Equal(1, await recovered.Set<Note>().CountAsync(Token));
        Assert.Equal(1, await Outgoing(recovered));
        Assert.Equal(
            1,
            await Incoming(recovered, "processed_at IS NOT NULL AND failure_count = 0")
        );
    }

    // The base class's save has run when the token is cancelled: completion and commit do not
    // observe it.
    [Fact]
    public async Task ProcessingStep_CancelledAfterTheHandlersSave_StillCompletesAndCommits()
    {
        var connection = await Database();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var script = new HandlerScript
        {
            BeforeReturning = (database, _) =>
            {
                database.SavedChanges += (_, _) => cancellation.Cancel();
                return Task.CompletedTask;
            },
        };
        await using var provider = Handling(connection, script);
        await ReceiveAsync(provider);

        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await ProcessAsync(provider, cancellation.Token)
        );

        Assert.True(cancellation.IsCancellationRequested);
        await using var observer = Context(connection);
        Assert.Equal(1, await observer.Set<Note>().CountAsync(Token));
        Assert.Equal(1, await Outgoing(observer));
        Assert.Equal(1, await Incoming(observer, "processed_at IS NOT NULL"));
    }

    // One handler and one context serve the whole batch. The rollback of the first delivery takes
    // back its rows, and what the context still tracks of them must not reach the second one: a
    // note that wasn't saved yet would be saved with it, and a saved one would be found although it
    // is gone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackedChanges_OfAFailedDelivery_AreNotThoseOfTheNextInItsStep(bool saved)
    {
        var connection = await Database();
        var tracked = new List<int>();
        var script = new HandlerScript();
        script.BeforeReturning = async (database, _) =>
        {
            tracked.Add(database.ChangeTracker.Entries().Count());
            if (script.Calls > 1)
                return;

            if (saved)
                await database.SaveChangesAsync(Token);

            throw new IOException("The handler failed.");
        };
        await using var provider = Handling(connection, script);
        await ReceiveAsync(provider);
        await ReceiveAsync(provider);

        Assert.Equal(new InboxProcessingResult(1, 1), await BatchAsync(provider));

        Assert.Equal([1, 1], tracked);
        await using var observer = Context(connection);
        Assert.Equal(1, await observer.Set<Note>().CountAsync(Token));
        Assert.Equal(1, await Outgoing(observer));
    }

    // What the application tracked before the first delivery is saved with it, as in a single step.
    [Fact]
    public async Task TrackedChanges_FromBeforeAStep_AreSavedWithItsFirstDelivery()
    {
        var connection = await Database();
        await using var provider = Handling(connection, new HandlerScript());
        await ReceiveAsync(provider);
        await ReceiveAsync(provider);

        Assert.Equal(
            new InboxProcessingResult(2, 0),
            await BatchAsync(provider, database => database.Add(new Note(Guid.NewGuid())))
        );

        await using var observer = Context(connection);
        Assert.Equal(3, await observer.Set<Note>().CountAsync(Token));
    }

    // EF keeps the ended transaction as the context's current one.
    [Fact]
    public async Task Delivery_WhoseTransactionEndedUnderneathEf_IsRejectedBeforeTheHandlerRuns()
    {
        var connection = await Database();
        var script = new HandlerScript();
        await using var provider = Handling(connection, script);
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WorkflowDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var delivery = new InboxDelivery(Message(), transaction.GetDbTransaction());
        await delivery.Transaction.CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope
                .ServiceProvider.GetRequiredKeyedService<IInboxHandler<WorkflowDatabase>>(
                    Subscription
                )
                .HandleAsync(delivery, Token)
        );

        Assert.Equal(0, script.Calls);
    }

    private ServiceProvider Handling(string connection, HandlerScript script)
    {
        var services = new ServiceCollection();
        services.AddSingleton(script);
        services.AddDbContext<WorkflowDatabase>(options => Provider.Use(options, connection));
        Harness.AddMessaging<WorkflowDatabase>(services);
        services.AddInboxHandler<WorkflowDatabase, NoteHandler>(Subscription);
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task<Guid> ReceiveAsync(ServiceProvider provider)
    {
        var message = Message();
        await using var scope = provider.CreateAsyncScope();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await scope.ServiceProvider.ReceiveAsync<WorkflowDatabase>(Subscription, message, Token)
        );
        return message.MessageId;
    }

    private static async Task<InboxProcessingResult> ProcessAsync(
        ServiceProvider provider,
        CancellationToken? token = null
    )
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessOneAsync<WorkflowDatabase>(
            Subscription,
            token ?? Token
        );
    }

    // Both deliveries in one transaction of one scope's context, committed.
    private static async Task<InboxProcessingResult> BatchAsync(
        ServiceProvider provider,
        Action<WorkflowDatabase>? before = null
    )
    {
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WorkflowDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            Token
        );
        before?.Invoke(database);
        var result = await scope
            .ServiceProvider.GetRequiredService<IInboxProcessor<WorkflowDatabase>>()
            .ProcessAsync(
                transaction.GetDbTransaction(),
                Subscription,
                scope.ServiceProvider.GetRequiredKeyedService<IInboxHandler<WorkflowDatabase>>(
                    Subscription
                ),
                10,
                Token
            );
        await transaction.CommitAsync(Token);
        return result;
    }

    private static IncomingMessage Message() =>
        new(Guid.NewGuid(), "orders", "orders.placed", 1, JsonElement.Parse("{}"));

    private sealed class HandlerScript
    {
        public int Calls { get; set; }

        public Func<WorkflowDatabase, DbTransaction, Task>? BeforeReturning { get; set; }
    }

    // Tracks a note, which the base class saves, and enqueues a reply.
    private sealed class NoteHandler(
        WorkflowDatabase database,
        IOutbox<WorkflowDatabase> outbox,
        HandlerScript script
    ) : EfInboxHandler<WorkflowDatabase>(database)
    {
        protected override async Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            script.Calls++;
            Database.Add(new Note(Guid.NewGuid()));
            await outbox.EnqueueAsync(
                transaction,
                new(Guid.NewGuid(), "replies", "orders.noted", 1, JsonElement.Parse("{}")),
                cancellationToken
            );
            if (script.BeforeReturning is { } step)
                await step(Database, transaction);
        }
    }
}
