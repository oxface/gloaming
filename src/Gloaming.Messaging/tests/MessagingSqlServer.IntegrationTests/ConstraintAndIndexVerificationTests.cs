using System.Text;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Beside the shared cases, what only SQL Server has: a hypothetical index, an index that a hint
// names, the clustered index and the names of constraints.
public sealed class ConstraintAndIndexVerificationTests(SqlServerFixture sqlServer)
    : ConstraintAndIndexVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("dbo", "outbox");
    private static readonly StorageTable Inbox = new("dbo", "inbox");
    private static readonly StorageTable Work = new("dbo", "work");

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);

    // The processing step names the inbox's pending index in a hint, and retention the processed one;
    // a release names the due intents' pending index, and retention the closed one. Each fails without
    // its index. No statement names another index, so an application may name that one as it likes.
    [Theory]
    [InlineData("inbox", "ix_pending", 1)]
    [InlineData("inbox", "ix_processed", 1)]
    [InlineData("inbox", "ix_dead_letters", 0)]
    [InlineData("due intents", "ix_pending", 1)]
    [InlineData("due intents", "ix_closed", 1)]
    [InlineData("due intents", "ix_message", 0)]
    public async Task Index_UnderAnotherName_FailsVerificationOnlyIfAStatementNamesIt(
        string role,
        string index,
        int differences
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == role);

        var found = await harness.DifferencesAsync(
            ddl,
            [Work],
            ddl.Create([Work]) + $"EXEC sp_rename 'dbo.work.{index}', 'own', 'INDEX';"
        );

        Assert.Equal(differences, found.Length);
        Assert.All(found, difference =>
            Assert.Contains(index, difference, StringComparison.Ordinal)
        );
    }

    // SQL Server finds the index of a hint under the collation of the catalog, which can ignore case
    // when the database doesn't. The verification has to give the same answer as retention.
    [Theory]
    [InlineData(
        "COLLATE Latin1_General_100_CS_AS WITH CATALOG_COLLATION = SQL_Latin1_General_CP1_CI_AS",
        true
    )]
    [InlineData("CONTAINMENT = PARTIAL COLLATE Latin1_General_100_CS_AS", true)]
    [InlineData("COLLATE Latin1_General_100_CS_AS", false)]
    public async Task InboxIndex_NamedInOtherCase_PassesVerificationOnlyIfRetentionFindsIt(
        string options,
        bool found
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(
            sqlServer,
            options
        );
        var ddl = harness.Texts.Single(text => text.Role == "inbox");

        string[] differences = await harness.DifferencesAsync(
            ddl,
            [Inbox],
            ddl.Create([Inbox]).Replace("ix_processed", "IX_PROCESSED", StringComparison.Ordinal)
        );

        await using var transaction = await harness.Connection.BeginTransactionAsync(
            TestContext.Current.CancellationToken
        );
        var failure = await Record.ExceptionAsync(() =>
            SqlServerInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                Inbox,
                "billing",
                "orders",
                DateTimeOffset.UtcNow,
                1,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(found, failure is null);
        Assert.Equal(found ? null : 308, (failure as SqlException)?.Number);
        Assert.Equal(found ? 0 : 1, differences.Length);
    }

    // A tuning tool leaves such an index behind: the catalog describes it, but it holds no rows.
    [Fact]
    public async Task HypotheticalIndex_InPlaceOfTheStoresIndex_FailsVerificationByItsColumns()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        string difference = Assert.Single(
            await harness.DifferencesAsync(
                ddl,
                [Outbox],
                ddl.Create([Outbox])
                    + """
                    DROP INDEX ix_dispatched ON dbo.outbox;
                    CREATE INDEX ix_dispatched ON dbo.outbox (route_key, dispatched_at, message_id)
                        WHERE dispatched_at IS NOT NULL WITH STATISTICS_ONLY = -1;
                    """
            )
        );

        Assert.Equal(
            1L,
            await harness.CountAsync(
                "SELECT count(*) FROM sys.indexes WHERE name = 'ix_dispatched' AND is_hypothetical = 1"
            )
        );
        Assert.Contains("dispatched_at", difference, StringComparison.Ordinal);
    }

    // A migration that changes one of these drops it by its name, so a name stays when a later
    // version changes what it stands for.
    [Theory]
    [InlineData(
        "outbox",
        "ck_work_attempts ck_work_failure_metadata ck_work_lease ck_work_payload ck_work_recovery_counts ck_work_recovery_state ck_work_redrive_metadata ck_work_schema df_work_available_at df_work_failure_count df_work_failures_since_redrive df_work_queued_at df_work_redrive_count df_work_revision pk_work"
    )]
    [InlineData(
        "inbox",
        "ck_work_failure_metadata ck_work_payload ck_work_receipt ck_work_recovery_counts ck_work_recovery_state ck_work_redrive_metadata ck_work_schema df_work_available_at df_work_failure_count df_work_failures_since_redrive df_work_receipt_id df_work_received_at df_work_redrive_count df_work_revision pk_work"
    )]
    [InlineData(
        "due intents",
        "ck_work_closed ck_work_payload ck_work_schema ck_work_state pk_work"
    )]
    [InlineData(
        "contributions",
        "ck_parts_payload ck_parts_schema ck_work_json ck_work_state ck_work_timeout fk_parts_set pk_parts pk_work"
    )]
    [InlineData("recurrence", "ck_work_json ck_work_state pk_work")]
    [InlineData(
        "workflows",
        "ck_work_continuation ck_work_json ck_work_pending_command ck_work_versions pk_work"
    )]
    public async Task Constraints_OfATableFromTheText_HaveNamesThatDeriveFromTheTables(
        string role,
        string names
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(
            harness
                .Texts.Single(text => text.Role == role)
                .Create([new("dbo", "work"), new("dbo", "parts")])
        );

        Assert.Equal(names.Split(' '), await harness.ConstraintNamesAsync());
    }

    // SQL Server keeps constraint names unique in a schema and at most 128 UTF-16 code units long.
    // A migration file is UTF-8, which has no form for half of a surrogate pair.
    [Fact]
    public async Task TableNames_AtTheIdentifierLimitInOneSchema_GiveConstraintsOfWholeCharactersAndDistinctNames()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        char first = 'a';
        foreach (var ddl in harness.Texts)
        {
            StorageTable[] tables =
            [
                .. Enumerable
                    .Range(0, ddl.Tables)
                    .Select(_ => new StorageTable(
                        "dbo",
                        first++ + string.Concat(Enumerable.Repeat("😀", 63)) + "w"
                    )),
            ];
            string sql = ddl.Create(tables);

            Assert.NotEqual(0, utf8.GetByteCount(sql));
            Assert.Empty(await harness.DifferencesAsync(ddl, tables, sql));
        }
    }

    // The order in which rows are stored decides which rows a statement locks and reads.
    [Theory]
    [InlineData("inbox", "UNIQUE CLUSTERED (received_at, receipt_id)")]
    [InlineData("contributions", "CLUSTERED (scope_key, work_id, generation_id)")]
    public async Task ClusteredIndex_CreatedNonclustered_FailsVerificationByItsColumns(
        string role,
        string index
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == role);
        StorageTable[] tables = [Work, new("dbo", "parts")];

        Assert.Contains(
            $"index is missing: {index}",
            Assert.Single(
                await harness.DifferencesAsync(
                    ddl,
                    tables,
                    ddl.Create(tables)
                        .Replace(" CLUSTERED INDEX", " INDEX", StringComparison.Ordinal)
                )
            ),
            StringComparison.Ordinal
        );
    }
}
