using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Another tenant or a key in other letter case finds no workflow, whatever the database's default
// collation.
public abstract class WorkflowKeyBehaviour(WorkflowHarness harness) : WorkflowSuite(harness)
{
    [Theory]
    [InlineData("beta", "workspace")]
    [InlineData("ALPHA", "workspace")]
    [InlineData("alpha", "Workspace")]
    public async Task KeyVariant_OnRead_FindsNoWorkflow(string tenant, string type)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        await using var db = Context(connection);
        var variant = Runner(methods.Define(type: type));

        Assert.Null(await Read(db, variant, started.Key with { TenantKey = tenant }));
        Assert.Equal(started, await Read(db, Runner(methods), started.Key));
    }

    // The primary key is the type and ID, so another tenant cannot use the ID again.
    [Theory]
    [InlineData("beta", "workspace")]
    [InlineData("ALPHA", "workspace")]
    public Task TenantVariant_OfAStoredKey_FindsNoWorkflowAndCannotStartAnother(
        string tenant,
        string type
    ) => AssertKeyVariantRunsNoTurn(tenant, type, taken: true);

    [Fact]
    public Task TypeVariant_OfAStoredKey_FindsNoWorkflowAndStartsAnother() =>
        AssertKeyVariantRunsNoTurn("alpha", "Workspace", taken: false);

    // A reply finds no workflow. A start stores another workflow unless the primary key is taken,
    // which it reports without a database error, so the transaction stays usable. Neither touches
    // the stored workflow or its outgoing request.
    private async Task AssertKeyVariantRunsNoTurn(string tenant, string type, bool taken)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var started = await Start(connection, methods, new(Guid.NewGuid(), "alpha"));
        var variant = started with { Key = started.Key with { TenantKey = tenant } };
        var runner = Runner(methods.Define(type: type));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var reply = () =>
                runner.HandleReplyAsync(
                    tx.GetDbTransaction(),
                    variant.Key,
                    Reply(variant, true),
                    Token
                );
            Assert.Null(await runner.ReadAsync(tx.GetDbTransaction(), variant.Key, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(reply);

            var start = () =>
                runner.StartAsync(tx.GetDbTransaction(), variant.Key, new("workspace"), Token);
            if (taken)
                await Assert.ThrowsAsync<InvalidOperationException>(start);
            else
                Assert.Equal(1, (await start()).Version);

            Assert.Equal(taken ? 1 : 2, await Stored(db));
            Assert.Equal(taken ? 1 : 2, await Outgoing(db));
        }

        await AssertStored(connection, methods, started.Key, started, 1);
    }
}
