using Gloaming.Agents.Behaviour;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Sqlite.Tests;

// The default is the store's own, whatever the database, so one database proves it. That a server's
// payload column has no limit of its own is in ServerColumnBehaviour.
public sealed class SqliteCheckpointBudgetTests(SqliteFixture sqlite)
    : CheckpointBudgetBehaviour(new SqliteDatabase(sqlite))
{
    private const int DefaultCheckpointBudget = 8 * 1024 * 1024;

    [Fact]
    public async Task Checkpoint_AtTheDefaultBudgetOrOneByteOver_IsAdmittedOnlyAtEightMiB()
    {
        await using var database = Open(await DatabaseAsync());
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        using var within = Checkpoint(DefaultCheckpointBudget);
        using var beyond = Checkpoint(DefaultCheckpointBudget + 1);

        await store.CreateCheckpointAsync("session", within.RootElement);
        var refused = await Assert.ThrowsAsync<AgentCheckpointTooLargeException>(async () =>
            await store.CreateCheckpointAsync("session", beyond.RootElement)
        );

        Assert.Equal(DefaultCheckpointBudget + 1, refused.Bytes);
        Assert.Equal(DefaultCheckpointBudget, refused.MaxBytes);
        Assert.Single(await database.Set<AgentCheckpoint>().AsNoTracking().ToArrayAsync(Token));
    }
}
