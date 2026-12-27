using System.Text;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Beside the shared cases, what only SQL Server has: constraints and indexes that are disabled, a
// hypothetical index, an index that a hint names, the clustered index and the names of constraints.
public sealed class ConstraintAndIndexVerificationTests(SqlServerFixture sqlServer)
    : ConstraintAndIndexVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("dbo", "outbox");
    private static readonly StorageTable Inbox = new("dbo", "inbox");

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);

    // SQL Server then drops a second row of the same key with a warning, and the store takes it for
    // a stored one.
    [Theory]
    [InlineData(
        "outbox",
        "PRIMARY KEY (message_id),",
        "PRIMARY KEY (message_id) WITH (IGNORE_DUP_KEY = ON),",
        "message_id"
    )]
    [InlineData(
        "inbox",
        "(received_at, receipt_id);",
        "(received_at, receipt_id) WITH (IGNORE_DUP_KEY = ON);",
        "receipt_id"
    )]
    public async Task UniqueKey_ThatIgnoresDuplicates_FailsVerificationByItsColumns(
        string role,
        string key,
        string other,
        string column
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == role);
        var tables = harness.NewTables(ddl);

        string difference = Assert.Single(
            await harness.DifferencesAsync(
                ddl,
                tables,
                ddl.Create(tables).Replace(key, other, StringComparison.Ordinal)
            )
        );

        Assert.Contains(column, difference, StringComparison.Ordinal);
        Assert.Contains("IGNORE_DUP_KEY", difference, StringComparison.Ordinal);
    }

    // The processing step names the inbox's pending index in a hint and fails without it. No
    // statement names another index, so an application may name that one as it likes.
    [Theory]
    [InlineData("ix_pending", 1)]
    [InlineData("ix_processed", 0)]
    public async Task InboxIndex_UnderAnotherName_FailsVerificationOnlyIfAStatementNamesIt(
        string index,
        int differences
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == "inbox");

        var found = await harness.DifferencesAsync(
            ddl,
            [Inbox],
            ddl.Create([Inbox]) + $"EXEC sp_rename 'dbo.inbox.{index}', 'own', 'INDEX';"
        );

        Assert.Equal(differences, found.Length);
        Assert.All(found, difference =>
            Assert.Contains(index, difference, StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData("ALTER INDEX ix_dispatched ON dbo.outbox DISABLE", "dispatched_at", "REBUILD")]
    [InlineData(
        "ALTER TABLE dbo.outbox NOCHECK CONSTRAINT ck_outbox_schema",
        "schema_version",
        "CHECK CONSTRAINT"
    )]
    [InlineData(
        "ALTER TABLE dbo.outbox NOCHECK CONSTRAINT ck_outbox_schema; ALTER TABLE dbo.outbox CHECK CONSTRAINT ck_outbox_schema",
        "schema_version",
        "CHECK CONSTRAINT"
    )]
    public async Task CheckOrIndex_NotInForce_FailsVerificationByItsColumn(
        string sql,
        string column,
        string remedy
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        string difference = Assert.Single(
            await harness.DifferencesAsync(ddl, [Outbox], ddl.Create([Outbox]) + sql)
        );

        Assert.Contains(column, difference, StringComparison.Ordinal);
        Assert.Contains(remedy, difference, StringComparison.Ordinal);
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
            harness.Texts.Single(text => text.Role == role).Create([new("dbo", "work")])
        );

        Assert.Equal(names.Split(' '), await harness.ConstraintNamesAsync());
    }

    // SQL Server keeps constraint names unique in a schema and at most 128 characters long. A
    // migration file is UTF-8, which has no form for half of a surrogate pair.
    [Fact]
    public async Task TableNames_AtTheIdentifierLimitInOneSchema_GiveConstraintsOfWholeCharactersAndDistinctNames()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        foreach (var ddl in harness.Texts)
        {
            var table = new StorageTable(
                "dbo",
                ddl.Role[..1] + string.Concat(Enumerable.Repeat("😀", 63)) + "w"
            );
            string sql = ddl.Create([table]);

            Assert.NotEqual(0, utf8.GetByteCount(sql));
            Assert.Empty(await harness.DifferencesAsync(ddl, [table], sql));
        }
    }

    // The order in which rows are stored decides how the inbox's other indexes behave.
    [Fact]
    public async Task ClusteredIndex_CreatedNonclustered_FailsVerificationByItsColumns()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == "inbox");

        Assert.Contains(
            "UNIQUE CLUSTERED (received_at, receipt_id)",
            Assert.Single(
                await harness.DifferencesAsync(
                    ddl,
                    [Inbox],
                    ddl.Create([Inbox])
                        .Replace("UNIQUE CLUSTERED", "UNIQUE", StringComparison.Ordinal)
                )
            ),
            StringComparison.Ordinal
        );
    }
}
