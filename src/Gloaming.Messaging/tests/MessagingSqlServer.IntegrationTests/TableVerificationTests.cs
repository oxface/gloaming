using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The table verification suite on SQL Server, and what only SQL Server has: definitions hidden from
// a login, tempdb's collation, constraints and indexes that are disabled, and an index hint.
public sealed partial class TableVerificationTests(SqlServerFixture sqlServer)
    : TableVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("dbo", "outbox");
    private static readonly StorageTable Inbox = new("dbo", "inbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await Harness.CreateAsync(sqlServer);

    // The verification of each text, before it uses the connection, which nobody opened.
    [Fact]
    public async Task TableName_OverTheIdentifierLimit_IsRejectedBeforeUsingTheConnection()
    {
        await using var connection = new SqlConnection();
        var tooLong = new StorageTable("billing", new string('t', 129));
        foreach (var ddl in Harness.Ddl)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                ddl.Verify(connection, [tooLong, new("billing", "other")], Token)
            );
    }

    // Without the right, SQL Server returns the rows and hides their text. Neither "no difference"
    // nor "every check is missing" would be true.
    [Fact]
    public async Task RuntimeLogin_WithoutViewDefinition_IsRejectedByItsNameUntilItIsGranted()
    {
        await using var harness = await Harness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeUserAsync("SELECT, INSERT, UPDATE");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(runtime.Connection, Outbox, Token)
        );
        Assert.Contains("VIEW DEFINITION", failure.Message, StringComparison.Ordinal);

        await harness.ExecuteAsync($"GRANT VIEW DEFINITION ON dbo.outbox TO [{runtime.Name}]");
        await SqlServerMessagingSchema.VerifyOutboxTableAsync(runtime.Connection, Outbox, Token);
    }

    // SQL Server doesn't tell this login that the table exists.
    [Fact]
    public async Task RuntimeLogin_WithoutAnyRightOnTheTable_FailsVerificationByTheTablesName()
    {
        await using var harness = await Harness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeUserAsync(null);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(runtime.Connection, Outbox, Token)
        );

        Assert.Contains(
            "dbo.outbox",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    // A session setting that opens a transaction with the first statement that reads a table. The
    // verification opens none for itself, and ends none that the caller's own statement opened.
    [Fact]
    public async Task ImplicitTransactions_OnTheConnection_KeepTheCallersWorkAndAreLeftWithoutATransaction()
    {
        await using var harness = await Harness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(
            SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
                + "\nCREATE TABLE orders (id int NOT NULL);"
        );
        await harness.ExecuteAsync("SET IMPLICIT_TRANSACTIONS ON");

        await SqlServerMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
        Assert.Equal(0, await harness.CountAsync("SELECT @@TRANCOUNT"));

        await harness.ExecuteAsync("INSERT INTO orders VALUES (1), (2), (3)");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );
        await harness.ExecuteAsync("COMMIT; SET IMPLICIT_TRANSACTIONS OFF");
        Assert.Equal(3, await harness.CountAsync("SELECT count(*) FROM orders"));
    }

    // Every Gloaming table on SQL Server has checks and defaults, whose text would be hidden too.
    [Fact]
    public async Task RuntimeLogin_WithoutViewDefinitionOnAnIndexFilter_IsRejectedByItsName()
    {
        await using var harness = await Harness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(FilteredSql("dbo.filtered"));
        await using var runtime = await harness.RuntimeUserAsync("SELECT, INSERT, UPDATE");
        var verification = new SqlServerTableVerification(
            "sample",
            "dbo",
            "filtered",
            FilteredSql("#expected"),
            "#expected"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            verification.FindDifferencesAsync(runtime.Connection, Token)
        );
        Assert.Contains("VIEW DEFINITION", failure.Message, StringComparison.Ordinal);
        Assert.Empty(await verification.FindDifferencesAsync(harness.Connection, Token));

        static string FilteredSql(string table) => $"""
            CREATE TABLE {table} (id int NOT NULL, note nvarchar(10) NULL);
            CREATE INDEX noted ON {table} (id) WHERE note IS NOT NULL;
            """;
    }

    // A migration that is still running on another table. The database is small, so SQL Server
    // prefers to scan its catalog, and a scan waits for every uncommitted row.
    [Fact]
    public async Task UncommittedMigration_OfAnotherTable_DoesNotBlockTheVerification()
    {
        await using var harness = await Harness.CreateAsync(sqlServer);
        foreach (var ddl in harness.Texts)
            await harness.ExecuteAsync(ddl.Create([new("dbo", ddl.Role)]));
        await harness.ExecuteAsync("CREATE TABLE dbo.changed (id int NOT NULL, note int NULL)");
        await using var other = await harness.OpenAsync();
        await using var transaction = await other.BeginTransactionAsync(Token);
        await using var migration = other.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText = """
            CREATE TABLE dbo.added (id int NOT NULL PRIMARY KEY CHECK (id > 0), note int NULL DEFAULT 1);
            CREATE INDEX noted ON dbo.added (note) WHERE note IS NOT NULL;
            ALTER TABLE dbo.changed ADD region int NOT NULL DEFAULT 1 CHECK (region > 0);
            CREATE INDEX regions ON dbo.changed (region) WHERE note IS NOT NULL;
            """;
        await migration.ExecuteNonQueryAsync(Token);

        await harness.ExecuteAsync("SET LOCK_TIMEOUT 2000");
        foreach (var ddl in harness.Texts)
            await ddl.Verify(harness.Connection, [new("dbo", ddl.Role)], Token);

        await transaction.CommitAsync(Token);
    }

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
        await using var harness = await Harness.CreateAsync(sqlServer);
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

    // A temporary table's columns take tempdb's collation or a contained database's, which is not
    // this database's. In the last two the catalog's names have yet another one, so names and
    // definitions don't compare or concatenate by themselves.
    [Theory]
    [InlineData("COLLATE French_CI_AS")]
    [InlineData("COLLATE French_CI_AS WITH CATALOG_COLLATION = SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("CONTAINMENT = PARTIAL COLLATE French_CI_AS")]
    public async Task Database_WithOtherCollations_PassesVerificationAndMissesNoKeyCollationAndNoIndex(
        string options
    )
    {
        await using var harness = await Harness.CreateAsync(sqlServer, options);
        foreach (var ddl in harness.Texts)
        {
            var tables = harness.NewTables(ddl);
            Assert.Empty(await harness.DifferencesAsync(ddl, tables, ddl.Create(tables)));

            tables = harness.NewTables(ddl);
            var text = new DdlText(ddl.Create(tables));
            var key = text.Columns.First(column =>
                column.Definition.Contains("COLLATE", StringComparison.Ordinal)
            );
            Assert.Contains(
                $"column {key.Name} ",
                Assert.Single(
                    await harness.DifferencesAsync(
                        ddl,
                        tables,
                        text.WithOnly(key, harness.OtherCollation(key.Definition)!)
                    )
                ),
                StringComparison.Ordinal
            );

            foreach (string index in new DdlText(ddl.Create(tables)).IndexKeys)
            {
                tables = harness.NewTables(ddl);
                Assert.Contains(
                    index,
                    Assert.Single(
                        await harness.DifferencesAsync(
                            ddl,
                            tables,
                            new DdlText(ddl.Create(tables)).WithoutIndex(index)
                        )
                    ),
                    StringComparison.Ordinal
                );
            }
        }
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
        await using var harness = await Harness.CreateAsync(sqlServer);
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
        await using var harness = await Harness.CreateAsync(sqlServer);
        var ddl = harness.Texts.Single(text => text.Role == "outbox");

        string difference = Assert.Single(
            await harness.DifferencesAsync(ddl, [Outbox], ddl.Create([Outbox]) + sql)
        );

        Assert.Contains(column, difference, StringComparison.Ordinal);
        Assert.Contains(remedy, difference, StringComparison.Ordinal);
    }

    // A migration that changes one of these drops it by its name, so a name stays when a later
    // version changes what it stands for.
    [Theory]
    [InlineData(
        "outbox",
        "ck_work_attempts ck_work_failure_metadata ck_work_lease ck_work_payload_json ck_work_recovery_counts ck_work_recovery_state ck_work_redrive_metadata ck_work_schema df_work_available_at df_work_failure_count df_work_failures_since_redrive df_work_queued_at df_work_redrive_count df_work_revision pk_work"
    )]
    [InlineData(
        "inbox",
        "ck_work_failure_metadata ck_work_payload_json ck_work_receipt ck_work_recovery_counts ck_work_recovery_state ck_work_redrive_metadata ck_work_schema df_work_available_at df_work_failure_count df_work_failures_since_redrive df_work_receipt_id df_work_received_at df_work_redrive_count df_work_revision pk_work"
    )]
    [InlineData(
        "workflows",
        "ck_work_continuation ck_work_definition ck_work_initial_input_json ck_work_operations_json ck_work_pending_command ck_work_state_json ck_work_version pk_work"
    )]
    public async Task Constraints_OfATableFromTheText_HaveNamesThatDeriveFromTheTables(
        string role,
        string names
    )
    {
        await using var harness = await Harness.CreateAsync(sqlServer);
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
        await using var harness = await Harness.CreateAsync(sqlServer);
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
        await using var harness = await Harness.CreateAsync(sqlServer);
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

    private sealed record RuntimeUser(string Name, SqlConnection Connection) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private sealed partial class Harness(string connectionString, SqlConnection connection)
        : TableVerificationHarness
    {
        public override DbConnection Connection => connection;

        public override async Task<DbConnection> OpenAsync()
        {
            var opened = new SqlConnection(connectionString);
            await opened.OpenAsync(Token);
            return opened;
        }

        public override IReadOnlyList<VerifiedDdl> Texts => Ddl;

        public override string BeginSql => "BEGIN TRANSACTION";

        public static IReadOnlyList<VerifiedDdl> Ddl { get; } =
        [
            VerifiedDdl.One(
                "outbox",
                SqlServerMessagingSchema.CreateOutboxTableSql,
                SqlServerMessagingSchema.VerifyOutboxTableAsync
            ),
            VerifiedDdl.One(
                "inbox",
                SqlServerMessagingSchema.CreateInboxTableSql,
                SqlServerMessagingSchema.VerifyInboxTableAsync
            ),
            VerifiedDdl.One(
                "workflows",
                SqlServerMessagingSchema.CreateWorkflowTableSql,
                SqlServerMessagingSchema.VerifyWorkflowTableAsync
            ),
        ];

        public override IReadOnlyList<string> AcceptedColumns { get; } =
        [
            "note nvarchar(50) NULL",
            "region nvarchar(10) NOT NULL DEFAULT 'eu'",
            "row_version rowversion",
            "position bigint IDENTITY",
            "doubled AS 2 PERSISTED NOT NULL",
        ];

        public override string TemporaryTablesSql =>
            "SELECT CASE WHEN OBJECT_ID('tempdb..#gloaming_expected_table') IS NULL THEN 0 ELSE 1 END";

        public static async Task<Harness> CreateAsync(
            SqlServerFixture sqlServer,
            string? databaseOptions = null
        )
        {
            string connectionString = databaseOptions is null
                ? await sqlServer.CreateDatabaseAsync(Token)
                : await sqlServer.CreateDatabaseAsync(databaseOptions, Token);
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(Token);
            var harness = new Harness(connectionString, connection);
            // The scenarios create hundreds of tables, and none has to survive a power failure.
            await harness.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED");
            return harness;
        }

        // Those that the text named, and not the server.
        public async Task<string[]> ConstraintNamesAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT name FROM sys.key_constraints WHERE is_system_named = 0
                UNION ALL SELECT name FROM sys.check_constraints WHERE is_system_named = 0
                UNION ALL SELECT name FROM sys.default_constraints WHERE is_system_named = 0
                """;
            await using var reader = await command.ExecuteReaderAsync(Token);
            var names = new List<string>();
            while (await reader.ReadAsync(Token))
                names.Add(reader.GetString(0));

            return [.. names.Order(StringComparer.Ordinal)];
        }

        // A login of its own, with these grants on every table and nothing else.
        public async Task<RuntimeUser> RuntimeUserAsync(string? grants)
        {
            string name = "runtime_" + Guid.NewGuid().ToString("N");
            const string password = "Table-proof-1";
            await ExecuteAsync(
                $"CREATE LOGIN [{name}] WITH PASSWORD = '{password}'; CREATE USER [{name}] FOR LOGIN [{name}];"
                    + (grants is null ? "" : $"GRANT {grants} ON SCHEMA::dbo TO [{name}];")
            );
            var runtime = new SqlConnection(
                new SqlConnectionStringBuilder(connectionString)
                {
                    UserID = name,
                    Password = password,
                }.ConnectionString
            );
            await runtime.OpenAsync(Token);
            return new(name, runtime);
        }

        public override IReadOnlyList<string> AcceptedStatements(string quotedTable) =>
            [
                $"CREATE INDEX own ON {quotedTable} (note);",
                $"ALTER TABLE {quotedTable} ADD CHECK (note <> '');",
            ];

        public override IEnumerable<string> OtherTypes(string definition) =>
            Others
                .Where(other => definition.StartsWith(other.Type, StringComparison.Ordinal))
                .Select(other => other.Other + definition[other.Type.Length..]);

        public override string? OtherCollation(string definition) =>
            Collation().IsMatch(definition) ? Collation().Replace(definition, "")
            : definition.StartsWith("nvarchar", StringComparison.Ordinal)
                ? Regex.Replace(
                    definition,
                    @"^nvarchar\(\w+\)",
                    "$0 COLLATE Latin1_General_100_BIN2"
                )
            : null;

        protected override StorageTable Table(int number) => new("dbo", $"verified]{number}");

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static (string Type, string Other)[] Others { get; } =
        [
            ("uniqueidentifier", "nvarchar(36)"),
            ("nvarchar(max)", "nvarchar(4000)"),
            ("nvarchar(256)", "nvarchar(255)"),
            ("nvarchar(256)", "varchar(256)"),
            ("nvarchar(128)", "nvarchar(127)"),
            ("int", "bigint"),
            ("bigint", "int"),
            ("datetimeoffset(7)", "datetimeoffset(3)"),
        ];

        [GeneratedRegex(@" COLLATE \w+")]
        private static partial Regex Collation();
    }
}
