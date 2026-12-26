using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Sqlite.Tests;

// The default is the store's own, whatever the database, so one database proves it. That a server's
// messages column has no limit of its own is in ServerColumnBehaviour.
public sealed class SqliteHistoryBudgetTests(SqliteFixture sqlite)
    : HistoryBudgetBehaviour(new SqliteDatabase(sqlite))
{
    private const int DefaultSnapshotBudget = 8 * 1024 * 1024;

#pragma warning disable MAAI001 // The native hook stores one snapshot directly.
    [Fact]
    public async Task Snapshot_AtTheDefaultBudgetOrOneByteOver_IsAdmittedOnlyAtEightMiB()
    {
        var connection = await DatabaseAsync();
        var empty = SnapshotBytes([new(ChatRole.User, "")]);
        foreach (var extra in new[] { 1, 0 })
        {
            await using var database = Open(connection);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var provider = new EfChatHistoryProvider<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "default-budget",
                "editor"
            );
            var agent = new ChatClientAgent(new RecordingClient());
            var session = await agent.CreateSessionAsync(Token);
            ChatMessage message = new(
                ChatRole.User,
                new string('x', DefaultSnapshotBudget - empty + extra)
            );
            var store = () => provider.InvokedAsync(new(agent, session, [message], []), Token);

            if (extra > 0)
            {
                var refused = await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(
                    async () =>
                        await store()
                );
                Assert.Equal(DefaultSnapshotBudget + 1, refused.Bytes);
                Assert.Equal(DefaultSnapshotBudget, refused.MaxBytes);
                Assert.Empty(await database.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
            }
            else
            {
                await store();
                Assert.Equal(
                    DefaultSnapshotBudget,
                    (await database.Set<AgentHistorySnapshot>().SingleAsync(Token)).Messages.Length
                );
            }

            await transaction.RollbackAsync(Token);
        }
    }
#pragma warning restore MAAI001
}
