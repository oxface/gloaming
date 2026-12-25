using Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests.Consumer;
using Gloaming.Messaging.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// EF applies a migration from the text that `dotnet ef` wrote, the mark of a STRICT table
// included. If the package reads that mark under another name, a consumer's older migrations lose
// STRICT.
public sealed class ConsumerMigrationTests
{
    [Fact]
    public async Task MappedTable_CreatedFromAConsumersMigrationFiles_PassesVerification()
    {
        const string database = "Data Source=consumer;Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(database);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = OrdersDbContext.Create(database);

        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        await SqliteMessagingSchema.VerifyOutboxTableAsync(
            connection,
            new StorageTable("main", "outbox"),
            TestContext.Current.CancellationToken
        );
    }
}
