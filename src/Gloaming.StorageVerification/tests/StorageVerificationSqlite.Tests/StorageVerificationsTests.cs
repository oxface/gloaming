using System.Data.Common;
using Gloaming.StorageVerification.Postgres.StorageAuthoring;
using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Data.Sqlite;

namespace Gloaming.StorageVerification.Sqlite.Tests;

// Several verifications in one call. What a table comparison finds on each database is proved by
// the Messaging suites, on the tables that Gloaming ships.
public sealed class StorageVerificationsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SeveralVerifications_WithDifferencesInMoreThanOne_FailWithEveryLineInOneException()
    {
        await using var connection = await OpenAsync(
            """
            CREATE TABLE first (id INTEGER NOT NULL);
            CREATE TABLE second (id INTEGER NOT NULL, name TEXT);
            """
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StorageVerifications.VerifyAsync(
                [Table("first"), Table("second"), Table("third")],
                connection,
                Token
            )
        );

        Assert.Collection(
            failure.Message.Split('\n')[1..],
            line =>
            {
                Assert.Contains("main.first", line, StringComparison.Ordinal);
                Assert.Contains("column name", line, StringComparison.Ordinal);
            },
            line => Assert.Contains("main.third", line, StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task SeveralVerifications_WithoutADifference_ReturnTheirNamesInOrder()
    {
        await using var connection = await OpenAsync(
            """
            CREATE TABLE first (id INTEGER NOT NULL, name TEXT);
            CREATE TABLE second (id INTEGER NOT NULL, name TEXT);
            """
        );

        Assert.Equal(
            ["sample table main.second", "sample table main.first"],
            await StorageVerifications.VerifyAsync(
                [Table("second"), Table("first")],
                connection,
                Token
            )
        );
    }

    // A verification that can't run has found nothing, so its message is not listed as a difference.
    [Fact]
    public async Task Verification_ThatCannotRun_EndsTheCallWithItsOwnMessage()
    {
        await using var connection = await OpenAsync("");
        var unreadable = new UnreadableVerification();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StorageVerifications.VerifyAsync([Table("first"), unreadable], connection, Token)
        );

        Assert.Equal(UnreadableVerification.Reason, failure.Message);
    }

    // SQLite keeps no index for such a key, because it is the rowid. No Gloaming table has one yet.
    [Theory]
    [InlineData("id INTEGER PRIMARY KEY", 0)]
    [InlineData("id INTEGER", 1)]
    [InlineData("id INTEGER PRIMARY KEY ON CONFLICT REPLACE", 1)]
    public async Task SqliteRowidKey_MissingOrWithAConflictClause_IsADifference(
        string column,
        int differences
    )
    {
        await using var connection = await OpenAsync($"CREATE TABLE numbered ({column});");
        var verification = new SqliteTableVerification(
            "sample",
            "main",
            "numbered",
            "CREATE TABLE temp.expected (id INTEGER PRIMARY KEY);",
            "expected"
        );

        var found = await verification.FindDifferencesAsync(connection, Token);

        Assert.Equal(differences, found.Count);
        Assert.All(found, difference =>
            Assert.Contains("primary key", difference, StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(null, typeof(ArgumentNullException))]
    [InlineData("", typeof(ArgumentException))]
    [InlineData(" \n", typeof(ArgumentException))]
    public void ExpectedTableScript_NullOrBlank_IsRejectedByEveryDatabase(
        string? script,
        Type refusal
    )
    {
        Func<TableVerification>[] verifications =
        [
            () => new PostgresTableVerification("sample", "public", "first", script!, "expected"),
            () => new SqlServerTableVerification("sample", "dbo", "first", script!, "#expected"),
            () => new SqliteTableVerification("sample", "main", "first", script!, "expected"),
        ];

        Assert.All(verifications, create =>
        {
            var failure = Assert.ThrowsAny<ArgumentException>(create);
            Assert.IsType(refusal, failure);
            Assert.Equal("createExpectedSql", failure.ParamName);
        });
    }

    // The DDL text would create an ordinary table under this name.
    [Fact]
    public void SqlServerExpectedTable_WithoutTheTemporaryPrefix_IsRejected() =>
        Assert.Throws<ArgumentException>("expectedTable", () =>
            new SqlServerTableVerification("sample", "dbo", "first", "CREATE …", "expected")
        );

    private static SqliteTableVerification Table(string name) =>
        new(
            "sample",
            "main",
            name,
            "CREATE TABLE temp.expected (id INTEGER NOT NULL, name TEXT);",
            "expected"
        );

    private static async Task<SqliteConnection> OpenAsync(string sql)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql + "SELECT 1";
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    private sealed class UnreadableVerification : IStorageVerification
    {
        public const string Reason = "The login needs a right.";

        public string Name => "unreadable";

        public Task<IReadOnlyList<string>> FindDifferencesAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException(Reason);
    }
}
