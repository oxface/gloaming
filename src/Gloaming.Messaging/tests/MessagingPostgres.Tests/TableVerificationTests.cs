using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The table verification suite on PostgreSQL, and what only PostgreSQL has: the rights of a runtime
// login, constraints and indexes that exist without being in force, and storage parameters.
public sealed partial class TableVerificationTests(PostgreSqlFixture postgres)
    : TableVerificationBehaviour
{
    private static readonly StorageTable Outbox = new("public", "outbox");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await Harness.CreateAsync(postgres);

    // The verification of each text, before it uses the connection, which nobody opened.
    [Fact]
    public async Task TableName_OverTheIdentifierLimit_IsRejectedBeforeUsingTheConnection()
    {
        await using var connection = new NpgsqlConnection();
        var tooLong = new StorageTable("billing", new string('t', 64));
        foreach (var ddl in Harness.Ddl)
            await Assert.ThrowsAsync<ArgumentException>(() =>
                ddl.Verify(connection, [tooLong, new("billing", "other")], Token)
            );
    }

    // An application's own login: it may read and write the table and create nothing in a schema.
    [Fact]
    public async Task RuntimeLogin_WithoutCreateOnAnySchema_PassesVerification()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeLoginAsync("SELECT, INSERT, UPDATE");

        await PostgresMessagingSchema.VerifyOutboxTableAsync(runtime, Outbox, Token);

        var refused = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var create = new NpgsqlCommand("CREATE TABLE own (id int)", runtime);
            await create.ExecuteNonQueryAsync(Token);
        });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    // The catalog is readable to every login, so no right on the table itself is needed.
    [Fact]
    public async Task RuntimeLogin_WithoutAnyRightOnTheTable_FailsVerificationOnlyByItsDifference()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
                + "ALTER TABLE outbox DROP CONSTRAINT ck_outbox_schema;"
        );
        await using var runtime = await harness.RuntimeLoginAsync(null);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(runtime, Outbox, Token)
        );

        Assert.Contains(
            "schema_version",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task RuntimeLogin_WithoutTheTemporaryRight_IsRejectedByItsName()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await using var runtime = await harness.RuntimeLoginAsync("SELECT");
        await harness.ExecuteAsync(
            $"REVOKE TEMPORARY ON DATABASE \"{harness.Connection.Database}\" FROM PUBLIC"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(runtime, Outbox, Token)
        );

        Assert.Contains("TEMPORARY", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOnlyConnection_ForTheVerification_IsRejectedAsReadOnly()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await harness.ExecuteAsync("SET default_transaction_read_only = on");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );

        Assert.Contains("read-only", failure.Message, StringComparison.Ordinal);
    }

    // The settings of the caller's session change how the catalog prints a definition.
    [Fact]
    public async Task CallersSession_WithItsOwnSearchPathAndQuoting_KeepsThemAndPassesVerification()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        var sets = new StorageTable("billing", "sets");
        var contributions = new StorageTable("billing", "contributions");
        await harness.ExecuteAsync(
            "CREATE SCHEMA billing;"
                + PostgresMessagingSchema.CreateContributionTablesSql(sets, contributions)
                + "SET search_path = billing; SET quote_all_identifiers = on;"
        );

        await PostgresMessagingSchema.VerifyContributionTablesAsync(
            harness.Connection,
            sets,
            contributions,
            Token
        );

        Assert.Equal(
            1,
            await harness.CountAsync(
                "SELECT count(*) WHERE current_setting('search_path') = 'billing' AND current_setting('quote_all_identifiers') = 'on'"
            )
        );
    }

    // The contributions reference the sets they were verified with, not another application's.
    [Fact]
    public async Task ContributionForeignKey_ToAnotherSetsTable_FailsVerificationByTheTableItNeeds()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        var sets = new StorageTable("public", "sets");
        var contributions = new StorageTable("public", "contributions");
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateContributionTablesSql(
                new("public", "other_sets"),
                contributions
            )
                + PostgresMessagingSchema.CreateContributionTablesSql(
                    sets,
                    new("public", "other_contributions")
                )
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyContributionTablesAsync(
                harness.Connection,
                sets,
                contributions,
                Token
            )
        );

        string difference = Assert.Single(failure.Message.Split('\n')[1..]);
        Assert.Contains("foreign key", difference, StringComparison.Ordinal);
        Assert.Contains("sets", difference, StringComparison.Ordinal);
    }

    // What CREATE INDEX CONCURRENTLY leaves behind when it fails.
    [Fact]
    public async Task ClaimIndex_LeftInvalid_FailsVerificationByItsColumns()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(PostgresMessagingSchema.CreateOutboxTableSql(Outbox));
        await harness.ExecuteAsync(
            "UPDATE pg_index SET indisvalid = false WHERE indrelid = 'outbox'::regclass AND pg_get_indexdef(indexrelid) LIKE '%(available_at,%'"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );

        string difference = Assert.Single(failure.Message.Split('\n')[1..]);
        Assert.Contains("available_at", difference, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NOT VALID", "VALIDATE CONSTRAINT")]
    [InlineData("NOT ENFORCED", "ENFORCED")]
    public async Task Check_NotInForce_FailsVerificationByItsColumnUntilItIs(
        string option,
        string remedy
    )
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
                + $"""
                ALTER TABLE outbox DROP CONSTRAINT ck_outbox_schema;
                ALTER TABLE outbox ADD CONSTRAINT own CHECK (schema_version > 0) {option};
                """
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );
        string difference = Assert.Single(failure.Message.Split('\n')[1..]);
        Assert.Contains("schema_version", difference, StringComparison.Ordinal);
        Assert.Contains(remedy, difference, StringComparison.Ordinal);

        await harness.ExecuteAsync(
            """
            ALTER TABLE outbox DROP CONSTRAINT own;
            ALTER TABLE outbox ADD CONSTRAINT other CHECK (schema_version > 0);
            """
        );
        await PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }

    // The column's type fills it, so an insert that leaves it out succeeds.
    [Fact]
    public async Task OwnColumn_RequiredWithItsDomainsDefault_PassesVerification()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
                + """

                CREATE DOMAIN region AS text DEFAULT 'eu';
                ALTER TABLE outbox ADD COLUMN region region NOT NULL;
                """
        );

        await PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }

    // A queue table that is updated often is a usual reason to tune them.
    [Fact]
    public async Task StorageParameters_TunedOnTheTableAndItsIndex_PassVerification()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            PostgresMessagingSchema
                .CreateOutboxTableSql(Outbox)
                .Replace(
                    "(available_at, queued_at, message_id)",
                    "(available_at, queued_at, message_id) WITH (fillfactor = 70, deduplicate_items = off)",
                    StringComparison.Ordinal
                ) + "ALTER TABLE outbox SET (fillfactor = 70);"
        );

        await PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token);
    }

    // A unique constraint enforces what the DDL text's unique index does. A deferrable one can't
    // decide ON CONFLICT.
    [Theory]
    [InlineData("", 0)]
    [InlineData("DEFERRABLE", 1)]
    public async Task UniqueConstraint_InPlaceOfTheUniqueIndex_PassesVerificationUnlessDeferrable(
        string option,
        int differences
    )
    {
        await using var harness = await Harness.CreateAsync(postgres);
        var ddl = harness.Texts.Single(text => text.Role == "due intents");
        StorageTable[] tables = [new("public", "due")];

        var found = await harness.DifferencesAsync(
            ddl,
            tables,
            ddl.Create(tables)
                .Replace(
                    "CREATE UNIQUE INDEX ON \"public\".\"due\" (message_id);",
                    $"ALTER TABLE due ADD UNIQUE (message_id) {option};",
                    StringComparison.Ordinal
                )
        );

        Assert.Equal(differences, found.Length);
        Assert.All(found, difference =>
            Assert.Contains("message_id", difference, StringComparison.Ordinal)
        );
    }

    // In this session the DDL text's own type name would find the application's type.
    [Fact]
    public async Task ColumnOfAnotherSchemasType_WithTheSameName_FailsVerificationByItsName()
    {
        await using var harness = await Harness.CreateAsync(postgres);
        await harness.ExecuteAsync(
            "CREATE DOMAIN public.jsonb AS pg_catalog.jsonb;"
                + PostgresMessagingSchema
                    .CreateOutboxTableSql(Outbox)
                    .Replace("payload jsonb", "payload public.jsonb", StringComparison.Ordinal)
                + "SET search_path = public, pg_catalog;"
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(harness.Connection, Outbox, Token)
        );

        Assert.Contains(
            "column payload ",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
    }

    private sealed partial class Harness(string connectionString, NpgsqlConnection connection)
        : TableVerificationHarness
    {
        public override DbConnection Connection => connection;

        public override async Task<DbConnection> OpenAsync()
        {
            var opened = new NpgsqlConnection(connectionString);
            await opened.OpenAsync(Token);
            return opened;
        }

        public override IReadOnlyList<VerifiedDdl> Texts => Ddl;

        public static IReadOnlyList<VerifiedDdl> Ddl { get; } =
        [
            VerifiedDdl.One(
                "outbox",
                PostgresMessagingSchema.CreateOutboxTableSql,
                PostgresMessagingSchema.VerifyOutboxTableAsync
            ),
            VerifiedDdl.One(
                "inbox",
                PostgresMessagingSchema.CreateInboxTableSql,
                PostgresMessagingSchema.VerifyInboxTableAsync
            ),
            VerifiedDdl.One(
                "due intents",
                PostgresMessagingSchema.CreateDueIntentTableSql,
                PostgresMessagingSchema.VerifyDueIntentTableAsync
            ),
            VerifiedDdl.Pair(
                "contributions",
                PostgresMessagingSchema.CreateContributionTablesSql,
                PostgresMessagingSchema.VerifyContributionTablesAsync
            ),
            VerifiedDdl.One(
                "recurrence",
                PostgresMessagingSchema.CreateRecurringIntentTableSql,
                PostgresMessagingSchema.VerifyRecurringIntentTableAsync
            ),
            VerifiedDdl.One(
                "workflows",
                PostgresMessagingSchema.CreateWorkflowTableSql,
                PostgresMessagingSchema.VerifyWorkflowTableAsync
            ),
        ];

        public override IReadOnlyList<string> AcceptedColumns { get; } =
        [
            "note text",
            "region text NOT NULL DEFAULT 'eu'",
            "position bigint GENERATED ALWAYS AS IDENTITY",
            "doubled integer NOT NULL GENERATED ALWAYS AS (2) STORED",
        ];

        public override string TemporaryTablesSql =>
            "SELECT count(*) FROM pg_class WHERE relnamespace = pg_my_temp_schema()";

        public static async Task<Harness> CreateAsync(PostgreSqlFixture postgres)
        {
            var (connection, opened) = await NpgsqlHarness<Harness>.CreateDatabaseAsync(
                postgres,
                []
            );
            return new(connection, opened);
        }

        // A login of its own, with these grants on every table and nothing else.
        public async Task<NpgsqlConnection> RuntimeLoginAsync(string? grants)
        {
            string role = "runtime_" + Guid.NewGuid().ToString("N");
            await ExecuteAsync(
                $"CREATE ROLE \"{role}\" LOGIN PASSWORD 'table-proof' NOSUPERUSER;"
                    + (
                        grants is null
                            ? ""
                            : $"GRANT {grants} ON ALL TABLES IN SCHEMA public TO \"{role}\";"
                    )
            );
            var runtime = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(connectionString)
                {
                    Username = role,
                    Password = "table-proof",
                }.ConnectionString
            );
            await runtime.OpenAsync(Token);
            return runtime;
        }

        public override IReadOnlyList<string> AcceptedStatements(string quotedTable) =>
            [
                $"CREATE INDEX ON {quotedTable} (note);",
                $"ALTER TABLE {quotedTable} ADD CHECK (note <> '');",
                $"ALTER TABLE {quotedTable} ENABLE ROW LEVEL SECURITY;",
                $"CREATE POLICY own ON {quotedTable} USING (note IS NULL);",
            ];

        public override IEnumerable<string> OtherTypes(string definition)
        {
            if (Length().Match(definition) is { Success: true } sized)
                return
                [
                    Length()
                        .Replace(
                            definition,
                            $"({int.Parse(sized.Groups[1].ValueSpan, CultureInfo.InvariantCulture) - 1})",
                            1
                        ),
                    definition.Replace(
                        "character varying" + sized.Value,
                        "text",
                        StringComparison.Ordinal
                    ),
                ];

            // A generated receipt ID is compared with a uuid, which leaves its column no other type.
            return definition.Contains("gen_random_uuid", StringComparison.Ordinal)
                ? []
                : Others
                    .Where(other => definition.StartsWith(other.Type, StringComparison.Ordinal))
                    .Select(other => other.Other + definition[other.Type.Length..]);
        }

        public override string? OtherCollation(string definition) =>
            definition.Contains(" COLLATE \"C\"", StringComparison.Ordinal)
                ? definition.Replace(" COLLATE \"C\"", "", StringComparison.Ordinal)
            : definition.StartsWith("text", StringComparison.Ordinal)
                ? "text COLLATE \"C\"" + definition["text".Length..]
            : definition.StartsWith("character varying(128)", StringComparison.Ordinal)
                ? definition + " COLLATE \"C\""
            : null;

        // A name that the catalog prints inside each index definition, before its columns.
        protected override StorageTable Table(int number) =>
            new("public", $"verified{number}\" USING btree (y) WITH (z)");

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static (string Type, string Other)[] Others { get; } =
        [
            ("uuid", "text"),
            ("text", "character varying(100)"),
            ("jsonb", "json"),
            ("integer", "bigint"),
            ("bigint", "integer"),
            ("timestamp with time zone", "timestamp(3) with time zone"),
        ];

        [GeneratedRegex(@"\((\d+)\)")]
        private static partial Regex Length();
    }
}
