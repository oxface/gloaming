using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Another tenant, or a key that a database collation may match but ordinal comparison does not
// (SQL Server's default ignores case and trailing spaces), finds no workflow.
public abstract partial class WorkflowBehaviour
{
    [Theory]
    [InlineData("beta", "workspace")]
    [InlineData("ALPHA", "workspace")]
    [InlineData("alpha ", "workspace")]
    [InlineData("alpha", "Workspace")]
    [InlineData("alpha", "workspace ")]
    public async Task KeyVariantsReadNoWorkflow(string tenant, string type)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        await using var db = Context(connection);
        var variant = Runner(db, methods.Define(type: type));

        Assert.Null(await variant.ReadAsync(started.Key with { TenantKey = tenant }, Token));
        Assert.Equal(started, await Runner(db, methods).ReadAsync(started.Key, Token));
    }

    // A reply finds no workflow, and a start inserts a new process. Where the column collation
    // equates the key with the stored one (always for a tenant variant, since the primary key is
    // the type and ID, and on SQL Server for a type variant), its insert fails at save. Neither
    // touches the stored process or its outgoing request.
    [Theory]
    [InlineData("beta", "workspace")]
    [InlineData("ALPHA", "workspace")]
    [InlineData("alpha ", "workspace")]
    [InlineData("alpha", "Workspace")]
    [InlineData("alpha", "workspace ")]
    public async Task KeyVariantsRunNoTurn(string tenant, string type)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        var variant = started with { Key = started.Key with { TenantKey = tenant } };
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var reply = () =>
                Runner(db, methods.Define(type: type))
                    .HandleReplyAsync(variant.Key, Reply(variant, true), Token);
            Assert.Equal(
                "No workflow exists for this admitted key.",
                (await Assert.ThrowsAsync<InvalidDataException>(reply)).Message
            );
        }

        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            bool taken = await db.Set<WorkflowInstanceRecord>()
                .AnyAsync(row => row.WorkflowType == type && row.Id == started.Key.Id, Token);
            // Only SQL Server's equality matches a type that differs in case or trailing spaces.
            Assert.Equal(
                type == "workspace" || Provider.Provider == DatabaseProvider.SqlServer,
                taken
            );
            await Runner(db, methods.Define(type: type))
                .StartAsync(variant.Key, new("workspace"), Token);
            if (taken)
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Token));
            else
                await db.SaveChangesAsync(Token);
        }

        await AssertStored(connection, methods, started.Key, started, 1);
    }
}
