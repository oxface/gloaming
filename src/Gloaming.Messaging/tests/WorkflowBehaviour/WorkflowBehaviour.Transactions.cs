using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

public abstract partial class WorkflowBehaviour
{
    [Fact]
    public async Task SaveGuardRejectsChangedOriginalConcurrencyToken()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), Token);
        var row = db.ChangeTracker.Entries<WorkflowInstanceRecord>().Single();
        row.Property(value => value.Version).OriginalValue = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Token));
        await tx.RollbackAsync(Token);
        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // A missing or ambient transaction, then in a fresh lease a returned request that names no
    // reply binding or doesn't keep the execution's command ID, fails before anything is tracked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransactionRuleAndReturnedRequestFailBeforeTracking(bool ambient)
    {
        var connection = await Database();
        var key = new WorkflowKey(Guid.NewGuid());
        var definition = ambient
            ? new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
                "workspace",
                1,
                WorkspaceMethods.Json
            )
                .StartWith(
                    (context, input) =>
                        WorkflowTurn<WorkspaceState>.Request(
                            new(Guid.NewGuid(), true, "create"),
                            Command(context, input),
                            "not-bound"
                        )
                )
                .Build()
            : new WorkspaceMethods { InvalidRequest = true }.Define();
        await using (var db = Context(connection))
        {
            // With the native transaction there, only the ambient rule can reject the operation.
            await using var native = ambient
                ? await db.Database.BeginTransactionAsync(Token)
                : null;
            using var scope = ambient
                ? new System.Transactions.TransactionScope(
                    System.Transactions.TransactionScopeAsyncFlowOption.Enabled
                )
                : null;
            Assert.Equal(
                Requirement,
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        Runner(db, definition).StartAsync(key, new("workspace"), Token)
                    )
                ).Message
            );
            Assert.Empty(db.ChangeTracker.Entries());
        }

        // The failure latched that lease.
        await using var fresh = Context(connection);
        await using var tx = await fresh.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            "A request must retain execution identity/tenant/correlation and name a reply binding.",
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Runner(fresh, definition).StartAsync(key, new("workspace"), Token)
                )
            ).Message
        );
        Assert.Empty(fresh.ChangeTracker.Entries());
    }

    [Fact]
    public async Task SignalCannotSelectAnArbitraryMethodOrRunWhileWaiting()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(db, methods).SignalAsync(first.Key, new RetryRelease(), Token)
            );
        }

        var activate = await Continue(connection, methods, first, true);
        var release = await Continue(connection, methods, activate, false);
        await Continue(connection, methods, release, false);
        await using var intervention = Context(connection);
        await using var interventionTx = await intervention.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Runner(intervention, methods)
                .SignalAsync(first.Key, new SetupWorkspace("wrong-signal"), Token)
        );
        Assert.DoesNotContain("retry", methods.Invocations);
    }

    [Fact]
    public async Task CandidateMutationBeforeHandlerFailureDoesNotChangeTrackedState()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        methods.ThrowAfterCandidateMutation = true;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), Token)
            );
            AssertNothingTrackedChanged(db);
            Assert.Equal(FailedState, await RejectedSave(db, asynchronous: true));
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    [Fact]
    public async Task PooledContextLeaseDoesNotCarryAnotherScopesProposal()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var services = new ServiceCollection();
        services.AddDbContextPool<WorkflowDatabase>(
            options => Provider.Use(options, connection),
            poolSize: 1
        );
        await using var provider = services.BuildServiceProvider();
        Guid objectId = Guid.Empty;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WorkflowDatabase>();
            if (attempt == 0)
                objectId = db.ContextId.InstanceId;
            else
                Assert.Equal(objectId, db.ContextId.InstanceId);

            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, methods).StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
            await db.SaveChangesAsync(Token);
            await tx.CommitAsync(Token);
        }

        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<WorkflowInstanceRecord>().CountAsync(Token));
    }

    [Fact]
    public async Task RolledBackStartLeavesNoProcessOrRequestAndFreshStartCanRecover()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, methods).StartAsync(key, new("workspace"), Token);
            await db.SaveChangesAsync(Token);
            await tx.RollbackAsync(Token);
        }

        await AssertStored(connection, methods, key, null, 0);
        Assert.Equal(1, (await Start(connection, methods, key)).Version);
    }

    [Fact]
    public async Task RolledBackContinuationRetainsPendingOperationAndFreshContextCanRetry()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), Token);
            await db.SaveChangesAsync(Token);
            await tx.RollbackAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, first, 1);
        Assert.Equal(2, (await Continue(connection, methods, first, true)).Version);
    }

    // Optimistic concurrency between writers. A single-writer database never reaches it: the
    // competitor cannot begin while the winner's transaction is open.
    [Fact]
    public async Task CompetingNativeTransactionsCommitOneTurnAndLosingRequestRollsBack()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var winner = Context(connection);
        await using var loser = Context(Provider.WithWriterWait(connection, 1));
        await using var winningTx = await winner.Database.BeginTransactionAsync(Token);
        if (Provider.SingleWriter)
        {
            var excluded = await Assert.ThrowsAnyAsync<DbException>(() =>
                loser.Database.BeginTransactionAsync(Token)
            );
            Assert.True(Provider.IsWriterExcluded(excluded));
            return;
        }

        await using var losingTx = await loser.Database.BeginTransactionAsync(Token);
        var committed = await Runner(winner, methods)
            .HandleReplyAsync(first.Key, Reply(first, true), Token);
        var rejected = await Runner(loser, methods)
            .HandleReplyAsync(first.Key, Reply(first, true), Token);
        Assert.NotEqual(committed.PendingCommandId, rejected.PendingCommandId);
        await winner.SaveChangesAsync(Token);
        await winningTx.CommitAsync(Token);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => loser.SaveChangesAsync(Token));
        await losingTx.RollbackAsync(Token);
        await using var observer = Context(connection);
        Assert.Equal(committed, await Runner(observer, methods).ReadAsync(first.Key, Token));
        Assert.Equal(2, await Outgoing(observer));
        Assert.Equal(0, await Outgoing(observer, MessageId(rejected.PendingCommandId)));
    }

    [Fact]
    public async Task SaveGuardRejectsAnAlteredProposal()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await Runner(db, methods).StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
        db
            .ChangeTracker.Entries<WorkflowInstanceRecord>()
            .Single()
            .Property(row => row.Version)
            .CurrentValue = 100;

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Token));
        await tx.RollbackAsync(Token);
        await using var observer = Context(connection);
        Assert.Empty(await observer.Set<WorkflowInstanceRecord>().ToArrayAsync(Token));
        Assert.Equal(0, await Outgoing(observer));
    }

    [Fact]
    public async Task SaveGuardRejectsTransactionSwitchAndDirectRowMutation()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var db = Context(connection))
        {
            await using (var tx = await db.Database.BeginTransactionAsync(Token))
            {
                await Runner(db, methods).StartAsync(key, new("workspace"), Token);
                await tx.RollbackAsync(Token);
            }

            await using var different = await db.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                "Save workflow proposals in their original native transaction.",
                await RejectedSave(db, asynchronous: true)
            );
        }

        await Start(connection, methods, key);
        await using var manual = Context(connection);
        await using var manualTx = await manual.Database.BeginTransactionAsync(Token);
        var row = await manual.Set<WorkflowInstanceRecord>().SingleAsync(Token);
        manual.Entry(row).Property(value => value.Version).CurrentValue = 9;
        await Assert.ThrowsAsync<InvalidOperationException>(() => manual.SaveChangesAsync(Token));
    }

    [Fact]
    public async Task SameScopeCannotExecuteAnotherTurnAfterAProposal()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var runner = Runner(db, methods);
        var first = await runner.StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
        await db.SaveChangesAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.HandleReplyAsync(first.Key, Reply(first, true), Token)
        );
    }

    [Fact]
    public async Task CancellationLeavesPersistedProgressUnchanged()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), cancelled.Token)
        );
        Assert.Equal(first, await Runner(db, methods).ReadAsync(first.Key, Token));
    }

    [Fact]
    public void MissingModelConfigurationFailsBeforeDatabaseAccess()
    {
        using var db = new UnconfiguredDatabase(
            Provider
                .Use(
                    new DbContextOptionsBuilder<UnconfiguredDatabase>(),
                    Provider.UnreachableConnection
                )
                .Options
        );
        Assert.Equal(
            "ConfigureWorkflows must map the provided workflow record.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    new EfWorkflow<UnconfiguredDatabase, SetupWorkspace, WorkspaceState>(
                        db,
                        new NeverOutbox(),
                        new WorkspaceMethods().Define()
                    )
                )
                .Message
        );
    }

    private sealed class UnconfiguredDatabase(DbContextOptions<UnconfiguredDatabase> options)
        : DbContext(options);

    private sealed class NeverOutbox : IOutbox<UnconfiguredDatabase>
    {
        public Task EnqueueAsync(
            System.Data.Common.DbTransaction transaction,
            OutgoingMessage message,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Must not be reached.");
    }
}
