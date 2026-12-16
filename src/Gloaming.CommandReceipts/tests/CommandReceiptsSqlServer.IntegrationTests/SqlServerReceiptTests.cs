using System.Data;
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
    public async Task SnapshotSettingIsTheOneTheBehaviourRunsUnder(bool readCommittedSnapshot)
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
    public async Task AcquireRequiresAReadCommittedTransaction(IsolationLevel isolation)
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

    public static TheoryData<string> RejectedNames =>
        [new string('a', 129), "receipts\0shadow", "", "   "];

    [Theory]
    [MemberData(nameof(RejectedNames))]
    public void StoreRejectsInvalidNamesWithTheRuleForThatParameter(string name)
    {
        AssertRule("schema", () => new SqlServerCommandReceipts(name));
        AssertRule("table", () => new SqlServerCommandReceipts("dbo", name));
    }

    [Fact]
    public void StoreAcceptsNamesOf128Characters()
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
