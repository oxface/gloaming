using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SQL Server finds a column under the collation of the catalog, which can be another one than the
// database's. The verification has to give the same answer as the store's own statement.
public sealed class ColumnNameVerificationTests(SqlServerFixture sqlServer)
{
    private const string CaseSensitive = "COLLATE Latin1_General_100_CS_AS";

    private static readonly StorageTable Outbox = new("dbo", "outbox");
    private static readonly StorageTable Inbox = new("dbo", "inbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // With the accent, no comparison that only ignores case gives the server's answer.
    [Theory]
    [InlineData("", "", true)]
    [InlineData(CaseSensitive, "", false)]
    [InlineData(CaseSensitive + " WITH CATALOG_COLLATION = SQL_Latin1_General_CP1_CI_AS", "", true)]
    [InlineData("CONTAINMENT = PARTIAL " + CaseSensitive, "", true)]
    [InlineData("COLLATE Latin1_General_100_CI_AI", "é", true)]
    [InlineData("COLLATE Latin1_General_100_CI_AS", "é", false)]
    public async Task Columns_SpelledInAnotherWay_PassVerificationOnlyIfTheStoreFindsThem(
        string options,
        string e,
        bool found
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(
            sqlServer,
            options
        );
        foreach (var ddl in harness.Texts)
        {
            StorageTable[] tables = [new("dbo", ddl.Role), new("dbo", "parts")];
            var text = new DdlText(ddl.Create(tables));
            string[] respelled =
            [
                .. text.Columns.Select(column => column.Name).Where(name => Spell(name) != name),
            ];

            string[] differences = await harness.DifferencesAsync(
                ddl,
                tables,
                text.Respelled(Spell)
            );

            // Each column by its own line: the text of a check alone would report the table too.
            Assert.Equal(found, differences.Length == 0);
            Assert.All(respelled, name =>
                Assert.Equal(
                    !found,
                    differences.Any(difference =>
                        difference.Contains($"column {name} ", StringComparison.Ordinal)
                    )
                )
            );
        }

        await AssertStoreAsync(harness, transaction =>
            new SqlServerOutbox<BillingStore>(Outbox).EnqueueAsync(
                transaction,
                new(Guid.NewGuid(), "billing", "invoiced", 1, Payload),
                Token
            )
        );
        await AssertStoreAsync(harness, transaction =>
            new SqlServerInbox<BillingStore>(Inbox).ReceiveAsync(
                transaction,
                "billing",
                new(Guid.NewGuid(), "orders", "placed", 1, Payload),
                Token
            )
        );

        string Spell(string name) =>
            e.Length == 0
                ? DdlText.InTitleCase(name)
                : name.Replace("e", e, StringComparison.Ordinal);

        // 207: invalid column name.
        async Task AssertStoreAsync(
            SqlServerTableVerificationHarness database,
            Func<SqlTransaction, Task> store
        )
        {
            await using var transaction = (SqlTransaction)
                await database.Connection.BeginTransactionAsync(Token);
            var failure = await Record.ExceptionAsync(() => store(transaction));
            Assert.Equal(found ? null : 207, (failure as SqlException)?.Number);
            Assert.Equal(found, failure is null);
        }
    }

    // The server ignores case in the names of the text and not in its literals.
    [Theory]
    [InlineData("CHECK (STATE <> '[state]')", 0)]
    [InlineData("CHECK (state <> '[STATE]')", 1)]
    public async Task Check_InOtherCase_PassesVerificationOnlyIfItsLiteralIsTheSame(
        string check,
        int differences
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync($"CREATE TABLE dbo.sample (state nvarchar(10) NULL, {check});");

        Assert.Equal(
            differences,
            (
                await DifferencesAsync(
                    harness,
                    "CREATE TABLE #expected (state nvarchar(10) NULL, CHECK (state <> '[state]'));"
                )
            ).Count
        );
    }

    // The server takes each of these for the column, or it would refuse the statement.
    [Fact]
    public async Task NameInACheckAndAFilter_ThatTheServerHoldsEqual_PassesVerification()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(
            sqlServer,
            "COLLATE Turkish_100_CI_AI"
        );
        foreach (string name in (string[])["class ", "claß", "clªss", "clᵃss"])
        {
            await harness.ExecuteAsync(
                $"""
                DROP TABLE IF EXISTS dbo.sample;
                CREATE TABLE dbo.sample (class int NULL, CHECK ([{name}] > 0));
                CREATE INDEX own ON dbo.sample (class) WHERE [{name}] IS NOT NULL;
                """
            );

            Assert.Empty(
                await DifferencesAsync(
                    harness,
                    """
                    CREATE TABLE #expected (class int NULL, CHECK (class > 0));
                    CREATE INDEX own ON #expected (class) WHERE class IS NOT NULL;
                    """
                )
            );
        }
    }

    // An application's own checks, which the store's nonnegative attempts always meet, are more than one
    // statement takes as parameters.
    [Fact]
    public async Task Outbox_WithMoreThanAThousandRespelledChecks_FindsItsFilteredIndex()
    {
        const string filter = "WHERE dispatched_at IS NOT NULL";
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        string ddl = SqlServerMessagingSchema.CreateOutboxTableSql(Outbox);
        Assert.Contains(filter, ddl, StringComparison.Ordinal);
        await harness.ExecuteAsync(
            ddl.Replace(filter, "WHERE [dispatched_at ] IS NOT NULL", StringComparison.Ordinal)
                + $"ALTER TABLE dbo.outbox ADD {string.Join(", ", Enumerable.Range(1, 1001).Select(number => $"CHECK ([ATTEMPTS] >= -{number})"))};"
        );

        await SqlServerMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }

    // The temporary table's catalog tells the two names apart, and the live table's can't hold both.
    [Fact]
    public async Task ExpectedColumns_ThatTheCatalogHoldsEqual_AreReported()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(
            sqlServer,
            "COLLATE Latin1_General_100_CI_AI"
        );
        await harness.ExecuteAsync("CREATE TABLE dbo.sample (e int NULL, CHECK (e > 0));");

        Assert.Contains(
            "column é ",
            Assert.Single(
                await DifferencesAsync(
                    harness,
                    "CREATE TABLE #expected (e int NULL, é int NULL, CHECK (e > 0));"
                )
            ),
            StringComparison.Ordinal
        );
    }

    // The verification reads the text of a filter before it describes the index.
    [Fact]
    public async Task Index_CreatedAgainWithAnotherFilterDuringTheVerification_IsReported()
    {
        const string create = "CREATE INDEX own ON dbo.sample (state) WHERE STATE ";
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync($"CREATE TABLE dbo.sample (state int NULL); {create} IS NULL;");
        await using var migration = await harness.OpenAsync();
        await using var recreate = migration.CreateCommand();
        recreate.CommandText = $"DROP INDEX own ON dbo.sample; {create} IS NOT NULL;";
        using var recreated = new BeforeCommand(
            command =>
                command.Connection == harness.Connection
                && command.Parameters.Contains("table")
                && command.Parameters["table"].Value is "[dbo].[sample]"
                && command.Parameters.Contains("expected"),
            _ => recreate.ExecuteNonQuery()
        );

        var differences = await DifferencesAsync(
            harness,
            """
            CREATE TABLE #expected (state int NULL);
            CREATE INDEX own ON #expected (state) WHERE state IS NULL;
            """
        );

        Assert.Equal(1, recreated.Count);
        Assert.Single(differences);
    }

    private static Task<IReadOnlyList<string>> DifferencesAsync(
        SqlServerTableVerificationHarness harness,
        string createExpectedSql
    ) =>
        new SqlServerTableVerification(
            "sample",
            "dbo",
            "sample",
            createExpectedSql,
            "#expected"
        ).FindDifferencesAsync(harness.Connection, Token);

    private static JsonElement Payload { get; } = JsonSerializer.SerializeToElement(new { });
}
