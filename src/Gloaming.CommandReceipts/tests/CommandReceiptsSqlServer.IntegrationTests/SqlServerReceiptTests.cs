using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// What only the SQL Server store does: one lock for every spelling of a table, and the plans it
// shares.
public sealed class SqlServerReceiptTests(SqlServerFixture sqlServer)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // SQL Server resolves names through the database's collation (case-insensitive by default)
    // and ignores trailing spaces, so each spelling names the one table [dbo].[Results]. The
    // holder has acquired but inserted nothing, so only the lock can refuse the second caller.
    [Theory]
    [InlineData("Results")]
    [InlineData("results")]
    [InlineData("Results ")]
    public async Task TableSpellings_ResolvingToOneTable_TakeTheSameLock(string spelling)
    {
        var harness = new SqlServerHarness(sqlServer, readCommittedSnapshot: false);
        await harness.CreateDatabaseAsync(Token);
        var store = new SqlServerCommandReceipts("dbo", "Results");
        var alias = new SqlServerCommandReceipts("dbo", spelling);
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var holder = new SqlConnection(harness.ConnectionString);
        await holder.OpenAsync(Token);
        await using (var table = holder.CreateCommand())
        {
            table.CommandText = store.CreateTableSql();
            await table.ExecuteNonQueryAsync(Token);
        }

        await using var held = holder.BeginTransaction();
        Assert.Null(await store.AcquireAsync(held, key, "input", Token));

        await using (var waiter = new SqlConnection(harness.ConnectionString))
        {
            await waiter.OpenAsync(Token);
            await using (var timeout = waiter.CreateCommand())
            {
                timeout.CommandText = "SET LOCK_TIMEOUT 400";
                await timeout.ExecuteNonQueryAsync(Token);
            }

            await using var waiting = waiter.BeginTransaction();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                alias.AcquireAsync(waiting, key, "input", Token)
            );
        }

        await store.RetainAsync(held, key, "input", new(1, "held"), Token);
        await held.CommitAsync(Token);

        await using var connection = new SqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var replay = connection.BeginTransaction();
        Assert.Equal(
            new CommandReceiptContent(1, "held"),
            await alias.AcquireAsync(replay, key, "input", Token)
        );
    }

    // Text parameters are declared nvarchar(4000), or nvarchar(max) past 4,000 characters, never
    // with the value's own length, so keys, inputs and results of different lengths share the
    // read's and the insert's cached plans.
    [Fact]
    public async Task CachedPlans_ForReceiptsOfDifferentLengths_AreSharedUpTo4000Characters()
    {
        var harness = new SqlServerHarness(sqlServer, readCommittedSnapshot: false);
        await harness.CreateDatabaseAsync(Token);
        string table = "plans_" + Guid.NewGuid().ToString("N");
        var store = new SqlServerCommandReceipts("dbo", table);
        await using var connection = await harness.OpenAsync(Token);
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = store.CreateTableSql();
            await create.ExecuteNonQueryAsync(Token);
        }

        async Task RetainAsync(int length)
        {
            string suffix = new('x', length % 50);
            var key = new CommandReceiptKey("tenant" + suffix, "publish" + suffix, Guid.NewGuid());
            await using var transaction = await connection.BeginTransactionAsync(Token);
            Assert.Null(await store.AcquireAsync(transaction, key, new string('i', length), Token));
            await store.RetainAsync(
                transaction,
                key,
                new string('i', length),
                new(1, new string('r', length)),
                Token
            );
            await transaction.CommitAsync(Token);
        }

        async Task<(int Reads, int Inserts)> CachedPlansAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(CASE WHEN CHARINDEX(N'SELECT format_version', statement.text) > 0 THEN 1 END),
                       COUNT(CASE WHEN CHARINDEX(N'INSERT INTO', statement.text) > 0 THEN 1 END)
                FROM sys.dm_exec_query_stats AS stats
                CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS statement
                WHERE CHARINDEX(@table, statement.text) > 0
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "table";
            parameter.Value = $"[dbo].[{table}]";
            command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        foreach (int length in new[] { 1, 37, 4000 })
            await RetainAsync(length);
        Assert.Equal((1, 1), await CachedPlansAsync());

        // Input and result declare nvarchar(max) past 4,000 characters: one more insert plan,
        // whatever the length.
        foreach (int length in new[] { 4001, 9000 })
            await RetainAsync(length);
        Assert.Equal((1, 2), await CachedPlansAsync());
    }
}
