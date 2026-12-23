using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.Tests;

// Each package's mapping demands the partitioned-records save guard by itself, so a consumer who
// adopts one package alone cannot save its records unguarded. No database is opened: the save
// coordinator refuses first, and a save that it lets through is suppressed.
public sealed class RecordMappingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    public Task RecordMapping_AloneWithoutTheSaveGuardRegistration_IsRejectedOnSave(
        string record
    ) =>
        record switch
        {
            "history" => AssertRefusedAsync(
                new AgentHistorySnapshot
                {
                    PartitionKey = "demo",
                    ConversationKey = "document",
                    AgentKey = "editor",
                    SessionKey = "session",
                    Id = "inserted",
                    Messages = "[]",
                }
            ),
            "checkpoint" => AssertRefusedAsync(
                new AgentCheckpoint
                {
                    PartitionKey = "demo",
                    ConversationKey = "document",
                    SessionId = "inserted",
                    CheckpointId = "inserted",
                    Sequence = 1,
                    Payload = "{}",
                }
            ),
            _ => AssertRefusedAsync(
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
            ),
        };

    private static async Task AssertRefusedAsync<TRecord>(TRecord record)
        where TRecord : class
    {
        await using var capabilities = new ServiceCollection().BuildServiceProvider();
        var options = new DbContextOptionsBuilder<OneRecordContext<TRecord>>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused")
            .ConfigureGloamingCapabilities<OneRecordContext<TRecord>>(capabilities)
            .AddInterceptors(new SuppressedSave())
            .Options;

        // Each save path starts from a context that has not saved yet.
        await using (var database = new OneRecordContext<TRecord>(options))
        {
            database.Add(record);
            Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        }

        await using (var database = new OneRecordContext<TRecord>(options))
        {
            database.Add(record);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
        }
    }

    // Maps one package's record only. EF caches a model per context type, so the record is a type
    // argument.
    private sealed class OneRecordContext<TRecord>(
        DbContextOptions<OneRecordContext<TRecord>> options
    ) : DbContext(options)
        where TRecord : class
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            if (typeof(TRecord) == typeof(AgentHistorySnapshot))
                modelBuilder.ConfigureAgentHistory("documents");
            else if (typeof(TRecord) == typeof(AgentCheckpoint))
                modelBuilder.ConfigureAgentCheckpoints("documents");
            else
                modelBuilder.ConfigureConversationTranscript("documents");
        }
    }

    // Runs after the save coordinator and keeps an admitted save from reaching a connection.
    private sealed class SuppressedSave : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        ) => InterceptionResult<int>.SuppressWithResult(0);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
    }
}
