using Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite;
using Gloaming.CommandReceipts.Sqlite;
using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// EF keeps one replacement of its SQL generator for a context, so the mapping packages of two
// families share the call that brings it.
public sealed class MappedStrictTablesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MessagingTablesAndReceipts_InOneContextWithOneCall_AreAllStrict()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        await using var context = new ModuleContext(connection);

        await context.Database.EnsureCreatedAsync(Token);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT group_concat(name || ' ' || strict, ', ' ORDER BY name) FROM pragma_table_list
            WHERE schema = 'main' AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
            """;
        Assert.Equal(
            "command_receipts 1, contributions 1, due_intents 1, inbox 1, notes 0, outbox 1, recurring_intents 1, sets 1, workflows 1",
            await command.ExecuteScalarAsync(Token)
        );
        await SqliteMessagingSchema.VerifyOutboxTableAsync(
            connection,
            new("main", "outbox"),
            Token
        );
        await new SqliteCommandReceipts("main").VerifyTableAsync(connection, Token);
    }

    private sealed class ModuleContext(SqliteConnection connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlite(connection).UseSqliteStrictTables();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder
                .ConfigureSqliteOutboxTable(new StorageTable("main", "outbox"))
                .ConfigureSqliteInboxTable(new StorageTable("main", "inbox"))
                .ConfigureSqliteDueIntentTable(new StorageTable("main", "due_intents"))
                .ConfigureSqliteContributionTables(
                    new StorageTable("main", "sets"),
                    new StorageTable("main", "contributions")
                )
                .ConfigureSqliteRecurringIntentTable(new StorageTable("main", "recurring_intents"))
                .ConfigureSqliteWorkflowTable(new StorageTable("main", "workflows"))
                .ConfigureSqliteCommandReceiptTable("main");
            modelBuilder.Entity<Note>().ToTable("notes");
        }
    }

    private sealed class Note
    {
        public int Id { get; init; }
    }
}
