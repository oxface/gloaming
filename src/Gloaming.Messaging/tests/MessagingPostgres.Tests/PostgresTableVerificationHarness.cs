using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// PostgreSQL's part of the table verification cases.
internal sealed partial class PostgresTableVerificationHarness(
    string connectionString,
    NpgsqlConnection connection
) : ServerTableVerificationHarness
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

    public static async Task<PostgresTableVerificationHarness> CreateAsync(
        PostgreSqlFixture postgres
    )
    {
        var (connection, opened) =
            await NpgsqlHarness<PostgresTableVerificationHarness>.CreateDatabaseAsync(postgres, []);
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

    public override string UniqueRole => "due intents";

    public override string WithOtherUniqueForm(string sql) =>
        UniqueIndex().Replace(sql, "ALTER TABLE ${table} ADD UNIQUE ${columns};");

    public override Task BoundWaitsAsync() => ExecuteAsync("SET lock_timeout = 2000");

    // CREATE INDEX CONCURRENTLY leaves an invalid index behind when it fails.
    public override IReadOnlyList<(string Disable, string[] Names, string Enable)> OutOfForce(
        string outboxSql
    )
    {
        string table = new DdlText(outboxSql).QuotedTables().First();
        const string add = "ADD CONSTRAINT ck_outbox_schema CHECK (schema_version > 0)";
        const string drop = "DROP CONSTRAINT ck_outbox_schema";
        return
        [
            (
                $"ALTER TABLE {table} {drop}, {add} NOT VALID;",
                ["schema_version", "VALIDATE CONSTRAINT"],
                $"ALTER TABLE {table} VALIDATE CONSTRAINT ck_outbox_schema;"
            ),
            (
                $"ALTER TABLE {table} {drop}, {add} NOT ENFORCED;",
                ["schema_version", "ENFORCED"],
                $"ALTER TABLE {table} {drop}, {add};"
            ),
            // New rows are checked, but a row from before can lack the value.
            (
                $"ALTER TABLE {table} ALTER COLUMN route_key DROP NOT NULL, ADD CONSTRAINT own_required NOT NULL route_key NOT VALID;",
                ["column route_key ", "VALIDATE CONSTRAINT"],
                $"ALTER TABLE {table} VALIDATE CONSTRAINT own_required;"
            ),
            (SetValid(false), ["available_at"], SetValid(true)),
        ];

        string SetValid(bool valid) =>
            $"UPDATE pg_index SET indisvalid = {valid} WHERE indrelid = '{table}'::regclass AND pg_get_indexdef(indexrelid) LIKE '%(available_at,%';";
    }

    // The verification reads only the catalog, so it waits for the catalog's own table.
    public override string HoldVerificationSql(string quotedTable) =>
        "LOCK TABLE pg_catalog.pg_attrdef IN ACCESS EXCLUSIVE MODE";

    public override Task WaitForBlockedSessionAsync() =>
        PostgreSqlSessions.WaitForBlockedAsync(connectionString, cancellationToken: Token);

    public override bool IsWaitFailure(Exception? failure) =>
        failure is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled };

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

    [GeneratedRegex(@"CREATE UNIQUE INDEX ON (?<table>.+) (?<columns>\([\w, ]+\));")]
    private static partial Regex UniqueIndex();

    [GeneratedRegex(@"\((\d+)\)")]
    private static partial Regex Length();
}
