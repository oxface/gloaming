using System.Data.Common;
using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Sqlite.Tests;

// What the runner decides from the definition or the turn, the same on every database, so it is
// proven here once and without a server.
public sealed class SqliteWorkflowDefinitionTests(SqliteFixture sqlite)
    : WorkflowSuite(new SqliteWorkflowHarness(sqlite))
{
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
                new StartHandler<SetupWorkspace, WorkspaceState>(
                    (context, input) =>
                        WorkflowTurn.Request(
                            new WorkspaceState(Guid.NewGuid(), true, "create"),
                            Command(
                                keepsCommandId
                                    ? context
                                    : context with
                                    {
                                        CommandId = Guid.NewGuid(),
                                    },
                                input
                            ),
                            keepsCommandId ? "unbound" : "bound"
                        )
                )
            )
            .OnReply<ResourceReply>(
                "bound",
                "ready",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(
                    (_, state, _) => WorkflowTurn.Complete(state)
                )
            )
            .Build();
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Runner(definition)
                .StartAsync(tx.GetDbTransaction(), new(Guid.NewGuid()), new("workspace"), Token)
        );
        Assert.Equal(0, await Outgoing(db));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("reply")]
    [InlineData("signal")]
    public async Task Turn_WhoseMethodReturnsNull_IsRejectedAndStoresNothing(string method)
    {
        var connection = await Database();
        var state = new WorkspaceState(Guid.NewGuid(), true, "pending");
        var runner = Runner(
            new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
                "workspace",
                1,
                JsonSerializerOptions.Web
            )
                .StartWith(
                    new StartHandler<SetupWorkspace, WorkspaceState>(
                        (context, input) =>
                            method switch
                            {
                                "reply" => WorkflowTurn.Request(
                                    state,
                                    Command(context, input),
                                    "answered"
                                ),
                                "signal" => WorkflowTurn.WaitForInput(state, "resume"),
                                _ => null!,
                            }
                    )
                )
                .OnReply<ResourceReply>(
                    "answered",
                    "resource.answered",
                    1,
                    new ReplyHandler<WorkspaceState, ResourceReply>((_, _, _) => null!)
                )
                .OnSignal<RetryRelease>(
                    "resume",
                    new SignalHandler<WorkspaceState, RetryRelease>((_, _, _) => null!)
                )
                .Build()
        );
        var key = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState>? stored = null;
        await using var db = Context(connection);
        if (method != "start")
        {
            await using var start = await db.Database.BeginTransactionAsync(Token);
            stored = await runner.StartAsync(
                start.GetDbTransaction(),
                key,
                new("workspace"),
                Token
            );
            await start.CommitAsync(Token);
        }

        await using (var tx = await db.Database.BeginTransactionAsync(Token))
        {
            var transaction = tx.GetDbTransaction();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                method switch
                {
                    "reply" => runner.HandleReplyAsync(
                        transaction,
                        key,
                        Reply(stored!, true),
                        Token
                    ),
                    "signal" => runner.SignalAsync(transaction, key, new RetryRelease(), Token),
                    _ => runner.StartAsync(transaction, key, new("workspace"), Token),
                }
            );
            await tx.CommitAsync(Token);
        }

        Assert.Equal(stored, await Read(db, runner, key));
        Assert.Equal(method == "reply" ? 1 : 0, await Outgoing(db));
    }

    // An application's own outbox can have been written without the check. Its enqueue then still
    // refuses the request, after the turn has written its row.
    [Fact]
    public async Task Outbox_WithoutItsOwnAdmitMethod_StoresRequestsAndRefusesALargeOneAtEnqueue()
    {
        var connection = await Database();
        var outbox = new EnqueueOnlyOutbox(new SqliteOutbox<WorkflowDatabase>(Harness.Outbox));
        var workflow = new SqliteWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(
            Processes,
            outbox,
            new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
                "workspace",
                1,
                JsonSerializerOptions.Web
            )
                .StartWith(
                    new StartHandler<SetupWorkspace, WorkspaceState>(
                        (context, input) =>
                            WorkflowTurn.Request(
                                new WorkspaceState(Guid.NewGuid(), true, "create"),
                                Command(context, input),
                                "answered"
                            )
                    )
                )
                .OnReply<ResourceReply>(
                    "answered",
                    "resource.answered",
                    1,
                    new ReplyHandler<WorkspaceState, ResourceReply>(
                        (_, state, _) => WorkflowTurn.Complete(state)
                    )
                )
                .Build()
        );
        await using var db = Context(connection);
        await using (var tx = await db.Database.BeginTransactionAsync(Token))
        {
            await workflow.StartAsync(
                tx.GetDbTransaction(),
                new(Guid.NewGuid()),
                new("workspace"),
                Token
            );
            await tx.CommitAsync(Token);
        }

        Assert.Equal(1, await Stored(db));
        Assert.Equal(1, await Outgoing(db));

        await using (var tx = await db.Database.BeginTransactionAsync(Token))
        {
            await Assert.ThrowsAsync<JsonException>(() =>
                workflow.StartAsync(
                    tx.GetDbTransaction(),
                    new(Guid.NewGuid()),
                    new(new string('x', JsonAdmission.DefaultMaxBytes)),
                    Token
                )
            );
            Assert.Equal(2, await Stored(db));
            Assert.Equal(2, outbox.Calls);
            await tx.RollbackAsync(Token);
        }

        Assert.Equal(1, await Stored(db));
        Assert.Equal(1, await Outgoing(db));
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
            new StartHandler<SetupWorkspace, WorkspaceState>(
                (context, input) =>
                    WorkflowTurn.Request(
                        new WorkspaceState(Guid.NewGuid(), true, "pending"),
                        Command(context, input),
                        "late"
                    )
            )
        );
        var frozen = builder.Build();
        // Changes to the builder or original options cannot change a definition already used for persistence.
        builder.OnReply<ResourceReply>(
            "late",
            "ready",
            1,
            new ReplyHandler<WorkspaceState, ResourceReply>(
                (context, state, reply) => WorkflowTurn.Complete(state)
            )
        );
        json.PropertyNamingPolicy = null;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var frozenRunner = Runner(frozen);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                frozenRunner.StartAsync(
                    tx.GetDbTransaction(),
                    new(Guid.NewGuid()),
                    new("workspace"),
                    Token
                )
            );
        }

        await using var fresh = Context(connection);
        await using var write = await fresh.Database.BeginTransactionAsync(Token);
        var laterRunner = Runner(builder.Build());
        await laterRunner.StartAsync(
            write.GetDbTransaction(),
            new(Guid.NewGuid()),
            new("workspace"),
            Token
        );
        await write.CommitAsync(Token);
        Assert.Equal(1, await Stored(fresh, "initial_input ->> '$.name' = 'workspace'"));
        Assert.Equal(1, await Stored(fresh, "initial_input ->> '$.Name' IS NULL"));
    }

    private sealed class EnqueueOnlyOutbox(IOutbox<WorkflowDatabase> inner)
        : IOutbox<WorkflowDatabase>
    {
        public int Calls { get; private set; }

        public Task EnqueueAsync(
            DbTransaction transaction,
            OutgoingMessage message,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            return inner.EnqueueAsync(transaction, message, cancellationToken);
        }
    }
}
