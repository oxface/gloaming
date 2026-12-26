using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using DemoProgram = Gloaming.Samples.AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Sqlite.Tests;

// A single-writer database holds its write lock from BEGIN, so two unlocked appends cannot
// overlap: the second reads the first's committed sequence, and only a row written past the stores
// can repeat one.
public sealed class SqliteDuplicateSequenceTests(SqliteFixture sqlite)
    : PersistenceProof(new SqliteDatabase(sqlite))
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
