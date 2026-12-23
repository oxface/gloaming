using Gloaming.Messaging.Workflows.EntityFrameworkCore;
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
    public async Task KeyVariant_OnRead_FindsNoWorkflow(string tenant, string type)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        await using var db = Context(connection);
        var variant = Runner(db, methods.Define(type: type));

        Assert.Null(await variant.ReadAsync(started.Key with { TenantKey = tenant }, Token));
        Assert.Equal(started, await Runner(db, methods).ReadAsync(started.Key, Token));
    }

    // The primary key is the type and ID, so a tenant variant's start fails at save. Whether a type
    // variant's does depends on the database, so each database's own suite proves that.
    [Theory]
    [InlineData("beta", "workspace")]
    [InlineData("ALPHA", "workspace")]
    [InlineData("alpha ", "workspace")]
    public Task TenantVariant_OfAStoredKey_FindsNoWorkflowAndCannotStartAnother(
        string tenant,
        string type
    ) => AssertKeyVariantRunsNoTurn(tenant, type, taken: true);

    // A reply finds no workflow, and a start inserts a new process, which fails at save where the
    // database equates its primary key with the stored one (taken). Neither touches the stored
    // process or its outgoing request.
    protected async Task AssertKeyVariantRunsNoTurn(string tenant, string type, bool taken)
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
            Assert.Equal(
                taken,
                await db.Set<WorkflowInstanceRecord>()
                    .AnyAsync(row => row.WorkflowType == type && row.Id == started.Key.Id, Token)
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
