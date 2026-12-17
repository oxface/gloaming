using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.Messaging.WorkflowPostgres.Tests.WorkflowProof;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

// A key that a database collation may match but ordinal comparison does not (SQL Server's default
// ignores case and trailing spaces) finds no workflow.
public sealed class LookupTests(PostgreSqlFixture fixture)
{
    [Theory]
    [InlineData("ALPHA", "workspace")]
    [InlineData("alpha ", "workspace")]
    [InlineData("alpha", "Workspace")]
    [InlineData("alpha", "workspace ")]
    public async Task KeyVariantsReadNoWorkflow(string tenant, string type)
    {
        var connection = await Database(fixture);
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        await using var db = Context(connection);
        var variant = Variant(db, methods, type);

        Assert.Null(await variant.ReadAsync(started.Key with { TenantKey = tenant }, Token));
        Assert.Equal(started, await Runner(db, methods).ReadAsync(started.Key, Token));
    }

    // A reply finds no workflow, and a start inserts a new process. Where the column collation
    // equates the key with the stored one (always for a tenant variant, since the primary key is
    // the type and ID, and on SQL Server for a type variant), its insert fails at save. Neither
    // touches the stored process or its outgoing request.
    [Theory]
    [InlineData("ALPHA", "workspace")]
    [InlineData("alpha ", "workspace")]
    [InlineData("alpha", "Workspace")]
    [InlineData("alpha", "workspace ")]
    public async Task KeyVariantsRunNoTurn(string tenant, string type)
    {
        var connection = await Database(fixture);
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        var variant = started with { Key = started.Key with { TenantKey = tenant } };
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var reply = () =>
                Variant(db, methods, type)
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
            await Variant(db, methods, type).StartAsync(variant.Key, new("workspace"), Token);
            if (taken)
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Token));
            else
                await db.SaveChangesAsync(Token);
        }

        await using var check = Context(connection);
        Assert.Equal(started, await Runner(check, methods).ReadAsync(started.Key, Token));
        Assert.Equal(1, await check.Set<OutboxRow>().CountAsync(Token));
    }

    private static EfWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState> Variant(
        WorkflowDatabase db,
        WorkspaceMethods methods,
        string type
    ) => new(db, new PostgresOutbox<WorkflowDatabase>(OutboxTable), methods.Define(type: type));
}
