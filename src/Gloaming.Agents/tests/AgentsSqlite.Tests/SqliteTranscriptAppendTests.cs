using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Sqlite.Tests;

// An append requires a transaction, so it writes in the one that it checked or not at all. The
// factory is the application's code that runs between the two; SQLite is enough, because which
// transaction the append names depends on no database.
public sealed class SqliteTranscriptAppendTests(SqliteFixture sqlite)
    : PersistenceProof(new SqliteDatabase(sqlite))
{
    [Fact]
    public async Task Append_WhoseTransactionEndsBeforeTheWrite_IsRefusedAndStoresNoRow()
    {
        await using var database = Open(await DatabaseAsync());
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var transcript = new EfConversationTranscript<DemoContext>(
            database,
            new CommittingFactory(database),
            "demo",
            "document"
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transcript.AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("value"),
                DateTimeOffset.UtcNow,
                Token
            )
        );

        Assert.Equal(0, await CountAsync(database, "entry"));
    }

    private sealed class CommittingFactory(DemoContext caller) : IDbContextFactory<DemoContext>
    {
        public DemoContext CreateDbContext() => throw new NotSupportedException();

        public async Task<DemoContext> CreateDbContextAsync(CancellationToken cancellationToken)
        {
            await caller.Database.CommitTransactionAsync(cancellationToken);
            return await caller.Contexts.CreateDbContextAsync(cancellationToken);
        }
    }
}
