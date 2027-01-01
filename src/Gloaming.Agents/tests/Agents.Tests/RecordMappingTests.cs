using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.Conventions;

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

    [Fact]
    public void RecordMapping_KeysAndIndexes_AreNamedAfterTheTable()
    {
        AssertNames(model => model.ConfigureAgentHistory("documents"), "pk_agent_history");
        AssertNames(model => model.ConfigureAgentHistory("documents", "edits"), "pk_edits");
        AssertNames(
            model => model.ConfigureAgentCheckpoints("documents"),
            "pk_agent_checkpoints",
            "ix_agent_checkpoints_sequence"
        );
        AssertNames(
            model => model.ConfigureAgentCheckpoints("documents", "steps"),
            "pk_steps",
            "ix_steps_sequence"
        );
        AssertNames(
            model => model.ConfigureConversationTranscript("documents"),
            "pk_conversation_entries",
            "ix_conversation_entries_sequence"
        );
        AssertNames(
            model => model.ConfigureConversationTranscript("documents", "messages"),
            "pk_messages",
            "ix_messages_sequence"
        );
        AssertNames(
            model => model.ConfigureConversationHeads("documents"),
            "pk_conversation_heads"
        );
        AssertNames(model => model.ConfigureConversationHeads("documents", "tops"), "pk_tops");

        static void AssertNames(Action<ModelBuilder> configure, params string[] names)
        {
            var model = new ModelBuilder();
            configure(model);
            var entity = Assert.Single(model.Model.GetEntityTypes());
            string?[] mapped =
            [
                .. entity.GetKeys().Select(key => key.GetName()),
                .. entity.GetIndexes().Select(index => index.GetDatabaseName()),
            ];
            Assert.Equal(names, mapped);
        }
    }

    // The limit counts bytes, so the longer name has as many characters as the longest one.
    [Theory]
    [InlineData("history", 60)]
    [InlineData("checkpoint", 51)]
    [InlineData("transcript", 51)]
    [InlineData("heads", 60)]
    public void RecordMapping_NameOverTheProvidersLimit_IsRefused(string record, int longest)
    {
        Configure(new string('t', longest));
        var exception = Assert.Throws<ArgumentException>(() =>
            Configure(new string('t', longest - 1) + "é")
        );
        Assert.Equal("table", exception.ParamName);

        void Configure(string table)
        {
            var model = NpgsqlConventionSetBuilder.CreateModelBuilder();
            if (record == "history")
                model.ConfigureAgentHistory("documents", table);
            else if (record == "checkpoint")
                model.ConfigureAgentCheckpoints("documents", table);
            else if (record == "heads")
                model.ConfigureConversationHeads("documents", table);
            else
                model.ConfigureConversationTranscript("documents", table);
        }
    }

    [Fact]
    public void ConfigureConversationHeads_MissingName_IsRefusedNamingItsParameter()
    {
        var model = new ModelBuilder();
        foreach (string? name in new[] { null, "", " " })
        {
            Assert.Equal(
                "schema",
                Assert
                    .ThrowsAny<ArgumentException>(() => model.ConfigureConversationHeads(name!))
                    .ParamName
            );
            Assert.Equal(
                "table",
                Assert
                    .ThrowsAny<ArgumentException>(() =>
                        model.ConfigureConversationHeads("documents", name!)
                    )
                    .ParamName
            );
        }

        Assert.Empty(model.Model.GetEntityTypes());
    }

    [Fact]
    public void ConfigureConversationHeads_Columns_AreKeyedByConversationAndGuardTheLastSequence()
    {
        var head = NpgsqlConventionSetBuilder
            .CreateModelBuilder()
            .ConfigureConversationHeads("documents")
            .Metadata;

        Assert.Equal("documents", head.GetSchema());
        Assert.Equal(
            ["partition_key", "conversation_key"],
            head.FindPrimaryKey()!.Properties.Select(x => x.GetColumnName())
        );
        Assert.All(head.FindPrimaryKey()!.Properties, x => Assert.Equal(200, x.GetMaxLength()));
        var last = head.FindProperty(nameof(ConversationHead.LastSequence))!;
        Assert.Equal("last_sequence", last.GetColumnName());
        Assert.True(last.IsConcurrencyToken);
    }

    private static async Task AssertRefusedAsync<TRecord>(TRecord record)
        where TRecord : class
    {
        await using var capabilities = new ServiceCollection().BuildServiceProvider();
        var options = new DbContextOptionsBuilder<OneRecordContext<TRecord>>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused")
            .UseGloamingSaveCoordinator<OneRecordContext<TRecord>>(capabilities)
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
