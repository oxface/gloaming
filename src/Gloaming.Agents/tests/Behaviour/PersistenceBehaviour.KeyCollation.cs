using System.Text.Json;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;

namespace Gloaming.Agents.Behaviour;

public abstract partial class PersistenceBehaviour
{
    // The stores scope their reads with key comparisons the database evaluates, so the column
    // collation decides what an opaque key matches. PostgreSQL and SQLite compare text exactly by
    // default. SQL Server's default collation ignores case, and its = ignores trailing spaces
    // under every collation, so there keys that differ only so read one scope.
    [Theory]
    [InlineData("demo", "DOCUMENT")]
    [InlineData("DEMO", "document")]
    [InlineData("demo", "document ")]
    [InlineData("demo ", "document")]
    public async Task TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsFoundOnlyWhereTheDatabaseEquatesKeys(
        string partition,
        string conversation
    )
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document"
            ).AppendAsync(
                Guid.NewGuid(),
                "note",
                1,
                JsonSerializer.SerializeToElement(new { text = "scoped" }),
                DateTimeOffset.UtcNow,
                Token
            );
            await transaction.CommitAsync(Token);
        }

        await using var read = Open(connection);
        var entries = await new EfConversationTranscript<DemoContext>(
            read,
            read.Contexts,
            partition,
            conversation
        ).ReadAsync(cancellationToken: Token);
        Assert.Equal(Provider.DefaultCollationIgnoresCase ? 1 : 0, entries.Count);
    }
}
