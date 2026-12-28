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
            StorageTable[] table = [new("dbo", ddl.Role)];
            var text = new DdlText(ddl.Create(table));
            string[] respelled =
            [
                .. text.Columns.Select(column => column.Name).Where(name => Spell(name) != name),
            ];

            string[] differences = await harness.DifferencesAsync(
                ddl,
                table,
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
    [InlineData("CHECK (STATE <> 'Open')", 0)]
    [InlineData("CHECK (state <> 'open')", 1)]
    public async Task Check_InOtherCase_PassesVerificationOnlyIfItsLiteralIsTheSame(
        string check,
        int differences
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync($"CREATE TABLE dbo.sample (state nvarchar(10) NULL, {check});");
        var verification = new SqlServerTableVerification(
            "sample",
            "dbo",
            "sample",
            "CREATE TABLE #expected (state nvarchar(10) NULL, CHECK (state <> 'Open'));",
            "#expected"
        );

        Assert.Equal(
            differences,
            (await verification.FindDifferencesAsync(harness.Connection, Token)).Count
        );
    }

    private static JsonElement Payload { get; } = JsonSerializer.SerializeToElement(new { });
}
