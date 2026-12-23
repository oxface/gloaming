using System.Text.Json;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// What the runner or EF decides from the context, the definition or the turn, the same on every
// database, so it is proven here once and without a server.
public sealed partial class SqliteWorkflowBehaviour
{
    // The connection string names no reachable database.
    [Fact]
    public async Task Turn_WithoutATransaction_IsRejectedBeforeConnecting()
    {
        await using var db = Context(Provider.UnreachableConnection);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Runner(db, new WorkspaceMethods())
                .StartAsync(new(Guid.NewGuid()), new("workspace"), Token)
        );
        Assert.Empty(db.ChangeTracker.Entries());
    }

    // As when EF's retry repeats the operation on the same context after a lost commit. The tracked
    // row still holds the turn that was rolled back, so the reply would pass for a duplicate.
    [Fact]
    public async Task Reply_RetriedOnTheContextOfARolledBackTurn_IsRejected()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        var reply = Reply(first, true);
        await using (var db = Context(connection))
        {
            await using (var lost = await db.Database.BeginTransactionAsync(Token))
            {
                await Runner(db, methods).HandleReplyAsync(first.Key, reply, Token);
                await db.SaveChangesAsync(Token);
                await lost.RollbackAsync(Token);
            }

            await using var retry = await db.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(db, methods).HandleReplyAsync(first.Key, reply, Token)
            );
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    [Fact]
    public async Task Turn_OfAnAlreadyTrackedWorkflow_IsRejectedAndStoresNothing()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Set<WorkflowInstanceRecord>().LoadAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), Token)
            );
            Assert.Equal(0, await db.SaveChangesAsync(Token));
            await tx.CommitAsync(Token);
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    // The runner tracks the process row whatever the context's default is. Untracked, the request
    // would commit without its process change.
    [Theory]
    [InlineData(QueryTrackingBehavior.NoTracking, false)]
    [InlineData(QueryTrackingBehavior.NoTracking, true)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution, false)]
    public async Task Turn_OnAContextThatDoesNotTrackByDefault_IsStoredAndASecondTurnIsRejected(
        QueryTrackingBehavior tracking,
        bool signal
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var current = await Start(connection, methods, new(Guid.NewGuid()));
        int requests = 1;
        if (signal)
        {
            current = await Continue(connection, methods, current, true);
            current = await Continue(connection, methods, current, false);
            current = await Continue(connection, methods, current, false);
            requests = 3;
        }

        WorkflowSnapshot<WorkspaceState> next;
        await using (var db = Context(connection))
        {
            db.ChangeTracker.QueryTrackingBehavior = tracking;
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var runner = Runner(db, methods);
            next = signal
                ? await runner.SignalAsync(current.Key, new RetryRelease(), Token)
                : await runner.HandleReplyAsync(current.Key, Reply(current, true), Token);
            await db.SaveChangesAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runner.HandleReplyAsync(next.Key, Reply(next, true), Token)
            );
            await tx.CommitAsync(Token);
        }

        Assert.Equal(current.Version + 1, next.Version);
        await AssertStored(connection, methods, current.Key, next, requests + 1);
    }

    // SQLite's single writer keeps competing turns from reaching this check, so the version changes
    // within the turn's own transaction.
    [Fact]
    public async Task Turn_WhoseStoredVersionChangedBeforeTheSave_FailsWithAConcurrencyException()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), Token);
            await db.Set<WorkflowInstanceRecord>()
                .ExecuteUpdateAsync(row => row.SetProperty(value => value.Version, 9), Token);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                db.SaveChangesAsync(Token)
            );
        }

        await AssertStored(connection, methods, first.Key, first, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Request_WithAnotherCommandIdOrAnUnboundContinuation_IsRejectedAndNotStored(
        bool keepsCommandId
    )
    {
        var connection = await Database();
        var definition = new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "workspace",
            1,
            JsonSerializerOptions.Web
        )
            .StartWith(
                (context, input) =>
                    WorkflowTurn.Request(
                        new WorkspaceState(Guid.NewGuid(), true, "create"),
                        Command(
                            keepsCommandId ? context : context with { CommandId = Guid.NewGuid() },
                            input
                        ),
                        keepsCommandId ? "unbound" : "bound"
                    )
            )
            .OnReply<ResourceReply>("bound", "ready", 1, (_, state, _) =>
                WorkflowTurn.Complete(state)
            )
            .Build();
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Runner(db, definition).StartAsync(new(Guid.NewGuid()), new("workspace"), Token)
        );
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(0, await Outgoing(db));
    }

    [Fact]
    public async Task DefinitionBindingsAndBuilderOptions_AfterTheirSourcesChange_KeepTheirOwnCopies()
    {
        var connection = await Database();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var builder = new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "frozen",
            1,
            json
        ).StartWith(
            (context, input) =>
                WorkflowTurn.Request(
                    new WorkspaceState(Guid.NewGuid(), true, "pending"),
                    Command(context, input),
                    "late"
                )
        );
        var frozen = builder.Build();
        // Changes to the builder or original options cannot change a definition already used for persistence.
        builder.OnReply<ResourceReply>("late", "ready", 1, (context, state, reply) =>
            WorkflowTurn.Complete(state)
        );
        json.PropertyNamingPolicy = null;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var frozenRunner = Runner(db, frozen);
            Assert.Equal(
                "A request must retain execution identity/tenant/correlation and name a reply binding.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        frozenRunner.StartAsync(new(Guid.NewGuid()), new("workspace"), Token)
                    )
                ).Message
            );
            Assert.Empty(db.ChangeTracker.Entries());
        }

        await using var fresh = Context(connection);
        await using var write = await fresh.Database.BeginTransactionAsync(Token);
        var laterRunner = Runner(fresh, builder.Build());
        await laterRunner.StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
        await fresh.SaveChangesAsync(Token);
        await write.CommitAsync(Token);
        var stored = await fresh.Set<WorkflowInstanceRecord>().SingleAsync(Token);
        Assert.Equal("workspace", stored.InitialInput.GetProperty("name").GetString());
        Assert.False(stored.InitialInput.TryGetProperty("Name", out _));
    }
}
