using Gloaming.CommandReceipts.Sqlite;
using Gloaming.Messaging.Sqlite;
using Gloaming.StorageVerification;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.StorageCompositionTests;

// One module registers storage of two families that know nothing of each other, and the one call
// verifies both. The database decides nothing about how the call combines them, so SQLite is
// enough. What a registration records on each database, and what a verification finds there, is
// proved in the family's suites.
public sealed class RegisteredStorageTests
{
    private const string Schema = "main";
    private const string Outbox = "sales_outbox";
    private const string Receipts = "sales_receipts";

    private static readonly string CreateOutboxSql = SqliteMessagingSchema.CreateOutboxTableSql(
        new(Schema, Outbox)
    );

    private static readonly string CreateReceiptsSql = new SqliteCommandReceipts(
        Schema,
        Receipts
    ).CreateTableSql();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutboxAndReceipts_RegisteredUnderOneStoreKey_AreVerifiedByTheOneCall()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, CreateOutboxSql);
        await ExecuteAsync(connection, CreateReceiptsSql);
        await using var services = Provider();

        Assert.Equal(
            [$"command-receipt table {Schema}.{Receipts}", $"outbox table {Schema}.{Outbox}"],
            await services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
    }

    [Fact]
    public async Task OutboxAndReceipts_EachWithADifference_FailTheOneCallInOneException()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(
            connection,
            CreateOutboxSql.Replace("trace_state", "old_state", StringComparison.Ordinal)
        );
        await ExecuteAsync(
            connection,
            CreateReceiptsSql.Replace("operation_id", "old_id", StringComparison.Ordinal)
        );
        await using var services = Provider();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );

        Assert.Contains(
            $"outbox table {Schema}.{Outbox}: column trace_state ",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            $"command-receipt table {Schema}.{Receipts}: column operation_id ",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        return connection;
    }

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddSqliteOutbox<Sales>(new(Schema, Outbox));
        services.AddSqliteCommandReceipts<Sales>(Schema, Receipts);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class Sales;
}
