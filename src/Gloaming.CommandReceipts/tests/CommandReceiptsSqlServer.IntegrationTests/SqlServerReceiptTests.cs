using System.Data;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// What only the SQL Server store does: its isolation and identifier rules, and the setting it
// reads under READ_COMMITTED_SNAPSHOT.
public sealed class SqlServerReceiptTests(SqlServerFixture sqlServer)
{
    private const string IdentifierRule =
        "Use a nonblank SQL Server identifier of at most 128 characters with no NUL character.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HarnessDatabase_WithReadCommittedSnapshotOnOrOff_HasThatSetting(
        bool readCommittedSnapshot
    )
    {
        var harness = new SqlServerHarness(sqlServer, readCommittedSnapshot);
        await harness.CreateDatabaseAsync(Token);
        await using var connection = await harness.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()";
        Assert.Equal(readCommittedSnapshot, (bool)(await command.ExecuteScalarAsync(Token))!);
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task Transaction_AtRepeatableReadSerializableOrSnapshot_IsRejectedOnAcquire(
        IsolationLevel isolation
    )
    {
        var harness = new SqlServerHarness(sqlServer, readCommittedSnapshot: false);
        await harness.CreateDatabaseAsync(Token);
        await using var connection = (SqlConnection)await harness.OpenAsync(Token);
        if (isolation == IsolationLevel.Snapshot)
        {
            await using var allow = connection.CreateCommand();
            allow.CommandText = "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON";
            await allow.ExecuteNonQueryAsync(Token);
        }

        await using var transaction = connection.BeginTransaction(isolation);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerHarness.Store.AcquireAsync(
                transaction,
                new("tenant-a", "publish", Guid.NewGuid()),
                "input",
                Token
            )
        );
        Assert.Equal("Acquire a command receipt in a ReadCommitted transaction.", error.Message);
    }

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
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                alias.AcquireAsync(waiting, key, "input", Token)
            );
            Assert.Equal(
                "SQL Server did not grant the command receipt lock (sp_getapplock returned -1).",
                error.Message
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

    public static TheoryData<string> RejectedNames =>
        [new string('a', 129), "receipts\0shadow", "", "   "];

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

    [Theory]
    [MemberData(nameof(RejectedNames))]
    public void Identifier_BlankOver128CharactersOrWithNul_IsRejected(string name)
    {
        AssertRule("schema", () => new SqlServerCommandReceipts(name));
        AssertRule("table", () => new SqlServerCommandReceipts("dbo", name));
    }

    [Fact]
    public void Identifier_Of128Characters_IsAccepted()
    {
        string name = new('a', 128);

        Assert.Contains(
            $"[{name}].[{name}]",
            new SqlServerCommandReceipts(name, name).CreateTableSql(),
            StringComparison.Ordinal
        );
    }

    private static void AssertRule(string parameter, Func<object> configure)
    {
        var error = Assert.Throws<ArgumentException>(configure);
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(IdentifierRule, parameter).Message, error.Message);
    }
}
