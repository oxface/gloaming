using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Sqlite.Tests;

// One seeded draft order, and what its database holds as another context reads it.
public abstract class SaveProof(SqliteFixture sqlite)
{
    protected SqliteDatabase Provider { get; } = new(sqlite);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static readonly Guid First = Guid.Parse("d21a0000-0000-0000-0000-000000000011");

    protected async Task<string> SetupAsync()
    {
        string connection = await Provider.CreateDatabaseAsync(Token);
        await using var setup = new Scenario(Provider, connection);
        await setup.Context.Database.EnsureCreatedAsync(Token);
        setup.Seed(First, 40);
        await setup.Context.SaveChangesAsync(Token);
        return connection;
    }

    protected async Task AssertStateAsync(
        string connection,
        bool submitted,
        decimal reserved,
        long version,
        int count
    )
    {
        await using var observer = new Scenario(Provider, connection);
        var root = await observer.ReadAsync(First, Token);
        Assert.NotNull(root);
        Assert.Equal(submitted, root.Submitted);
        Assert.Equal(submitted ? 2 : 1, root.Version);
        Assert.Equal(
            new AllowanceState(reserved, version, count, count),
            await observer.StateAsync(Token)
        );
    }
}
