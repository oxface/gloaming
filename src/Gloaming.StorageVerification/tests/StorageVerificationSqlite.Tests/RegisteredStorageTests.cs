using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.StorageVerification.Sqlite.Tests;

// The one call over what was recorded in the platform's container. What each registration method
// records is proved by the Messaging suites, on each database.
public sealed class RegisteredStorageTests
{
    private const string Expected = "CREATE TABLE temp.expected (id INTEGER NOT NULL, name TEXT);";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StoreKey_WithNothingRegisteredUnderIt_IsRejectedByItsName()
    {
        await using var connection = await OpenAsync(
            "CREATE TABLE first (id INTEGER NOT NULL, name TEXT);"
        );
        await using var services = Provider((typeof(Sales), Table("main", "first")));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Shipping>(connection, Token)
        );

        Assert.Contains(typeof(Shipping).ToString(), failure.Message, StringComparison.Ordinal);
    }

    // The connection is open and has no transaction, so nothing else refuses it.
    [Fact]
    public async Task EveryStoreKey_WithNothingRegistered_IsRejected()
    {
        await using var connection = await OpenAsync("");
        await using var services = Provider();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync(connection, Token)
        );
    }

    [Fact]
    public async Task OneTable_RecordedByTwoRegistrations_IsReportedOnce()
    {
        await using var connection = await OpenAsync("CREATE TABLE first (id INTEGER NOT NULL);");
        await using var services = Provider(
            (typeof(Sales), Table("main", "first")),
            (typeof(Sales), Table("main", "first"))
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
        Assert.Single(failure.Message.Split('\n')[1..]);

        await ExecuteAsync(connection, "ALTER TABLE first ADD COLUMN name TEXT;");
        Assert.Equal(
            ["sample table main.first"],
            await services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
    }

    // Both tables are called a.b.c. The one that lacks a column is found in either order.
    [Theory]
    [InlineData("a.b", "c", "a", "b.c")]
    [InlineData("a", "b.c", "a.b", "c")]
    public async Task TwoTables_WithOneName_AreBothVerified(
        string firstSchema,
        string firstTable,
        string secondSchema,
        string secondTable
    )
    {
        await using var connection = await OpenAsync(
            """
            ATTACH ':memory:' AS "a.b";
            ATTACH ':memory:' AS "a";
            CREATE TABLE "a.b"."c" (id INTEGER NOT NULL);
            CREATE TABLE "a"."b.c" (id INTEGER NOT NULL, name TEXT);
            """
        );
        await using var services = Provider(
            (typeof(Sales), Table(firstSchema, firstTable)),
            (typeof(Sales), Table(secondSchema, secondTable))
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );

        Assert.Contains(
            "column name",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    // One table that two registrations expect to reference different tables can satisfy only one.
    [Theory]
    [InlineData("sets", "other_sets")]
    [InlineData("other_sets", "sets")]
    public async Task OneTable_ExpectedToReferenceTwoOthers_IsVerifiedForBoth(
        string first,
        string second
    )
    {
        await using var connection = await OpenAsync(
            """
            CREATE TABLE sets (id INTEGER PRIMARY KEY);
            CREATE TABLE other_sets (id INTEGER PRIMARY KEY);
            CREATE TABLE contributions (id INTEGER NOT NULL REFERENCES sets (id));
            """
        );
        await using var services = Provider(
            (typeof(Sales), Referencing(first)),
            (typeof(Shipping), Referencing(second))
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync(connection, Token)
        );

        Assert.Contains(
            "other_sets",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(2, 1, 0)]
    [InlineData(1, 2, 0)]
    public async Task Tables_RegisteredInAnyOrder_AreReportedInTheOrderOfTheirNames(
        params int[] order
    )
    {
        await using var connection = await OpenAsync("");
        (Type, IStorageVerification)[] recorded =
        [
            (typeof(Shipping), Table("main", "alpha", "inbox")),
            (typeof(Sales), Table("main", "beta", "inbox")),
            (typeof(Shipping), Table("main", "alpha", "outbox")),
        ];
        await using var services = Provider([.. order.Select(index => recorded[index])]);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync(connection, Token)
        );

        Assert.Collection(
            failure.Message.Split('\n')[1..],
            line => Assert.Contains("inbox table main.alpha", line, StringComparison.Ordinal),
            line => Assert.Contains("inbox table main.beta", line, StringComparison.Ordinal),
            line => Assert.Contains("outbox table main.alpha", line, StringComparison.Ordinal)
        );
    }

    private static ServiceProvider Provider(
        params (Type StoreKey, IStorageVerification Verification)[] recorded
    )
    {
        var services = new ServiceCollection();
        foreach (var (storeKey, verification) in recorded)
            services.AddKeyedSingleton<IStorageVerification>(storeKey, verification);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static SqliteTableVerification Table(
        string schema,
        string name,
        string capability = "sample"
    ) => new(capability, schema, name, Expected, "expected");

    private static SqliteTableVerification Referencing(string table) =>
        new(
            "contribution",
            "main",
            "contributions",
            """
            CREATE TABLE temp.expected_sets (id INTEGER PRIMARY KEY);
            CREATE TABLE temp.expected (id INTEGER NOT NULL REFERENCES expected_sets (id));
            """,
            "expected"
        )
        {
            ReferencedTable = table,
        };

    private static async Task<SqliteConnection> OpenAsync(string sql)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Token);
        await ExecuteAsync(connection, sql + "SELECT 1");
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class Sales;

    private sealed class Shipping;
}
