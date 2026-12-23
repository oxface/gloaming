using System.Text.Json;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Messaging.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// What the runner decides from the definition or the turn, the same on every database, so it is proven here once and without a server.
public sealed partial class SqliteWorkflowBehaviour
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
            Runner(definition)
                .StartAsync(tx.GetDbTransaction(), new(Guid.NewGuid()), new("workspace"), Token)
        );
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
            var frozenRunner = Runner(frozen);
            Assert.Equal(
                "A request must retain execution identity/tenant/correlation and name a reply binding.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        frozenRunner.StartAsync(
                            tx.GetDbTransaction(),
                            new(Guid.NewGuid()),
                            new("workspace"),
                            Token
                        )
                    )
                ).Message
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

    // SQL Server ignores trailing spaces in an equality, so such a key would name another tenant's
    // workflow there.
    [Fact]
    public async Task TenantKey_EndingInASpace_IsRejected()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        await using var db = Context(connection);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Read(db, Runner(methods), started.Key with { TenantKey = "alpha " })
        );
    }
}
