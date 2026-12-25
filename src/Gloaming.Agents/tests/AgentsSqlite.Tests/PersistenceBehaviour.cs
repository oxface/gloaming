using System.Data.Common;
using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using DemoProgram = AgentPersistenceDemo.AdoptionJourney;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Agents.Sqlite.Tests;

// A single-writer database holds its write lock from BEGIN, so two unlocked appends cannot
// overlap: the second reads the first's committed sequence, and only a row written past the stores
// can repeat one.
public sealed partial class SqlitePersistenceTests(SqliteFixture sqlite)
    : PersistenceTests(new SqliteDatabase(sqlite))
{
    [Fact]
    public async Task DuplicateCheckpointSequence_FromAnUnlockedWriter_IsRejectedByTheUniqueIndex()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).CreateCheckpointAsync("session", JsonSerializer.SerializeToElement("first"));

        await AssertRefusedAsDuplicateAsync(
            connection,
            new AgentCheckpoint
            {
                PartitionKey = "demo",
                ConversationKey = "document",
                SessionId = "session",
                CheckpointId = "duplicate",
                Sequence = 1,
                Payload = "{}",
            }
        );
    }

    [Fact]
    public async Task DuplicateTranscriptSequence_FromAnUnlockedWriter_IsRejectedByTheUniqueIndex()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await DemoProgram
                .Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement("first"),
                    DateTimeOffset.UtcNow,
                    Token
                );
            await transaction.CommitAsync(Token);
        }

        await AssertRefusedAsDuplicateAsync(
            connection,
            new ConversationEntry
            {
                PartitionKey = "demo",
                ConversationKey = "document",
                Id = Guid.NewGuid(),
                Sequence = 1,
                Type = "message",
                SchemaVersion = 1,
                Payload = "{}",
            }
        );
    }

    // EF's SQLite provider begins IMMEDIATE transactions, which already hold the database's
    // single write lock until they end.
    protected override Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    // BEGIN itself fails with the database's busy error once a one-second wait elapses.
    protected override async Task AssertSecondWriterRefusedAsync(string connection)
    {
        await using var blocked = Open(Provider.WithWriterWait(connection, 1));
        var refused = await Assert.ThrowsAnyAsync<DbException>(() =>
            blocked.Database.BeginTransactionAsync(Token)
        );
        Assert.True(Provider.IsWriterExcluded(refused), refused.ToString());
    }

    private async Task AssertRefusedAsDuplicateAsync(string connection, object row)
    {
        await using var writer = Open(connection);
        writer.Add(row);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
            writer.SaveChangesAsync(Token)
        );
        Assert.True(
            Provider.IsUniqueViolation(Assert.IsAssignableFrom<DbException>(error.InnerException)),
            error.InnerException?.Message
        );
    }
}
