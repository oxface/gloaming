using Gloaming.Messaging.EntityFrameworkCore.SqlServer;
using Gloaming.Messaging.SqlServer;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlServer.IntegrationTests;

// The mapping and the DDL text describe the same tables. The verification finds what the mapping
// lacks; the catalog comparison also finds what it has in addition, and compares names. The
// connection owns its database, so SQL Server shows it the text of every definition.
public sealed class MappedTableTests(SqlServerFixture sqlServer)
{
    // Every table, column, constraint and index of the schema, with what SQL Server stores of each.
    // The order of the columns is left out: EF sorts them by name, and Gloaming's SQL names each
    // one.
    private const string Catalog = """
        SELECT 'table', t.name, t.temporal_type, t.is_memory_optimized, t.lock_escalation_desc
        FROM sys.tables t WHERE t.schema_id = SCHEMA_ID('app');

        SELECT 'column', t.name, c.name, y.name, c.max_length, c.precision, c.scale, c.collation_name,
            c.is_nullable, c.is_identity, c.is_computed, c.is_sparse, c.is_rowguidcol,
            c.is_ansi_padded, c.is_masked, c.generated_always_type
        FROM sys.tables t
        JOIN sys.columns c ON c.object_id = t.object_id
        JOIN sys.types y ON y.user_type_id = c.user_type_id
        WHERE t.schema_id = SCHEMA_ID('app');

        SELECT 'default', COL_NAME(d.parent_object_id, d.parent_column_id), d.name, d.is_system_named,
            d.definition
        FROM sys.default_constraints d WHERE d.schema_id = SCHEMA_ID('app');

        SELECT 'check', k.name, k.is_system_named, k.is_disabled, k.is_not_trusted, k.definition
        FROM sys.check_constraints k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'key', k.name, k.type, k.is_system_named
        FROM sys.key_constraints k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'foreign key', k.name FROM sys.foreign_keys k WHERE k.schema_id = SCHEMA_ID('app');

        SELECT 'index', i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
            i.ignore_dup_key, i.fill_factor, i.is_padded, i.is_disabled, i.allow_row_locks,
            i.allow_page_locks, i.optimize_for_sequential_key, p.data_compression_desc,
            i.filter_definition,
            (SELECT STRING_AGG(CONCAT_WS(' ', CAST(COL_NAME(x.object_id, x.column_id) AS nvarchar(max)),
                    x.is_descending_key, x.is_included_column), ', ')
                WITHIN GROUP (ORDER BY x.index_column_id)
                FROM sys.index_columns x WHERE x.object_id = i.object_id AND x.index_id = i.index_id)
        FROM sys.tables t
        JOIN sys.indexes i ON i.object_id = t.object_id
        JOIN sys.partitions p ON p.object_id = i.object_id AND p.index_id = i.index_id
        WHERE t.schema_id = SCHEMA_ID('app');
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Roles => new(MappedDdl.All.Select(ddl => ddl.Role));

    // The second name has brackets, and reads like a constraint that the DDL text has yet to name.
    // A name of 128 characters is cut in every constraint's name, in some between the two code
    // units of one character.
    public static MatrixTheoryData<string, string> RolesAndNames =>
        new(
            MappedDdl.All.Select(ddl => ddl.Role),
            [
                "work",
                "Work [in] CONSTRAINT ck_*_x progress",
                "w" + string.Concat(Enumerable.Repeat("😀", 63)) + "w",
            ]
        );

    // Each entity, and each of its properties beside the column. The consumer's snapshot stores
    // these names, so a line changes only in its second half, when a column is renamed.
    public static TheoryData<string, string> Names =>
        new()
        {
            {
                "outbox",
                """
                Gloaming.Outbox:app.work
                MessageId message_id
                Attempts attempts
                AvailableAt available_at
                CausationId causation_id
                CorrelationId correlation_id
                DeadLetteredAt dead_lettered_at
                DispatchedAt dispatched_at
                FailureCount failure_count
                FailuresSinceRedrive failures_since_redrive
                LastFailedAt last_failed_at
                LastFailureCode last_failure_code
                LastRedrivenAt last_redriven_at
                LeaseToken lease_token
                LeaseUntil lease_until
                MessageName message_name
                Payload payload
                QueuedAt queued_at
                RedriveCount redrive_count
                Revision revision
                RouteKey route_key
                SchemaVersion schema_version
                TenantKey tenant_key
                TraceParent trace_parent
                TraceState trace_state
                """
            },
            {
                "inbox",
                """
                Gloaming.Inbox:app.work
                SubscriptionKey subscription_key
                ProducerKey producer_key
                MessageId message_id
                AvailableAt available_at
                CausationId causation_id
                CorrelationId correlation_id
                DeadLetteredAt dead_lettered_at
                FailureCount failure_count
                FailuresSinceRedrive failures_since_redrive
                LastFailedAt last_failed_at
                LastFailureCode last_failure_code
                LastRedrivenAt last_redriven_at
                MessageName message_name
                Payload payload
                ProcessedAt processed_at
                ReceiptId receipt_id
                ReceivedAt received_at
                RedriveCount redrive_count
                Revision revision
                SchemaVersion schema_version
                TenantKey tenant_key
                TraceParent trace_parent
                TraceState trace_state
                """
            },
            {
                "workflows",
                """
                Gloaming.Workflow:app.work
                WorkflowType workflow_type
                Id id
                ContinuationName continuation_name
                DefinitionVersion definition_version
                InitialInput initial_input
                Operations operations
                PendingCommandId pending_command_id
                State state
                Status status
                TenantKey tenant_key
                Version version
                """
            },
        };

    [Theory]
    [MemberData(nameof(Names))]
    public void MappedTable_InTheModel_HasTheNamesThatSnapshotsStore(string role, string names)
    {
        using var context = MappingContext.Create(model =>
            MappedDdl.Of(role).Map(model, new("app", "work"))
        );
        var entity = Assert.Single(context.GetService<IDesignTimeModel>().Model.GetEntityTypes());

        Assert.Equal(
            names.Split('\n'),
            entity
                .GetProperties()
                .Select(property => $"{property.Name} {property.GetColumnName()}")
                .Prepend(entity.Name)
        );
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_WithANameLongerThan128Characters_IsRejected(string role)
    {
        var ddl = MappedDdl.Of(role);
        string tooLong = new('w', 129);

        Assert.Throws<ArgumentException>(() => ddl.Map(new(), new(tooLong, "work")));
        Assert.Throws<ArgumentException>(() => ddl.Map(new(), new("app", tooLong)));
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task MappedTable_CreatedByAMigration_PassesVerification(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable table = new("app", "work");
        await using var connection = await DatabaseAsync(MigrationSql(ddl, table));

        await ddl.Verify(connection, table, Token);
    }

    [Theory]
    [MemberData(nameof(RolesAndNames))]
    public async Task MappedTable_CreatedByAMigration_HasExactlyTheCatalogOfTheDdlText(
        string role,
        string name
    )
    {
        var ddl = MappedDdl.Of(role);
        StorageTable table = new("app", name);
        await using var connection = await DatabaseAsync("CREATE SCHEMA app", ddl.Text(table));
        string[] written = await CatalogAsync(connection);
        await ExecuteAsync(connection, $"DROP TABLE app.[{name.Replace("]", "]]")}]");

        foreach (string batch in MigrationSql(ddl, table))
            await ExecuteAsync(connection, batch);

        Assert.Equal(written, await CatalogAsync(connection));
    }

    // Each module has a context of its own, so EF cannot see that a name is taken.
    [Fact]
    public async Task MappedTables_OfSeveralModulesInOneSchema_AreAllCreated()
    {
        string[] modules = ["billing", "sales"];

        await using var connection = await DatabaseAsync([
            .. modules.SelectMany(module =>
                MappedDdl.All.SelectMany(ddl =>
                    MigrationSql(ddl, new("app", $"{module}_{ddl.Role}"))
                )
            ),
        ]);

        foreach (string module in modules)
        foreach (var ddl in MappedDdl.All)
            await ddl.Verify(connection, new("app", $"{module}_{ddl.Role}"), Token);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_MappedTwice_GivesTheSameMigration(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable table = new("app", "work");

        Assert.Equal(
            MigrationSql(ddl, table),
            MigrationSql(ddl with { Map = ddl.Map + ddl.Map }, table)
        );
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_InAContextWithConventionsForItsTypes_GivesTheSameMigration(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable table = new("app", "work");

        Assert.Equal(
            MigrationSql(ddl, table),
            MigrationSql(
                ddl with
                {
                    Map = (model, mapped) => ddl.Map(model.UseNamedDefaultConstraints(), mapped),
                },
                table,
                conventions =>
                {
                    conventions.Properties<string>().UseCollation("French_CI_AS");
                    conventions.Properties<DateTimeOffset>().HavePrecision(3);
                    conventions.Properties<Guid>().HaveConversion<string>();
                }
            )
        );
    }

    // The README's steps for an application that has the tables. An older release, which names one
    // column differently, has another check and gives another default, wrote the table as DDL text.
    // The application then maps it and empties the first migration, which leaves that release's
    // model as the snapshot and runs nothing.
    [Fact]
    public async Task MappedTable_AddedAfterTheDdlTextCreatedIt_IsAlteredInPlaceByTheNextMigration()
    {
        StorageTable table = new("app", "work");
        string older = SqlServerMessagingSchema
            .CreateOutboxTableSql(table)
            .Replace("route_key", "destination")
            .Replace("CHECK (attempts >= 0)", "CHECK (attempts > 0)")
            .Replace("[df_work_revision] DEFAULT 0", "[df_work_revision] DEFAULT 1");
        await using var connection = await DatabaseAsync(
            "CREATE SCHEMA app",
            older,
            """
            INSERT INTO app.work
                (message_id, destination, message_name, schema_version, payload, attempts)
            VALUES (NEWID(), 'orders', 'order-placed', 1, '[]', 1);
            """
        );
        using var snapshot = MappingContext.Create(model =>
        {
            var outbox = model
                .ConfigureSqlServerOutboxTable(table)
                .Entity("Gloaming.Outbox:app.work");
            outbox.Property("RouteKey").HasColumnName("destination");
            outbox.Property("Revision").HasDefaultValueSql("1");
            outbox.Metadata.RemoveCheckConstraint("ck_work_attempts");
            outbox.ToTable(work => work.HasCheckConstraint("ck_work_attempts", "attempts > 0"));
        });
        using var updated = MappingContext.Create(model =>
            model.ConfigureSqlServerOutboxTable(table)
        );
        var target = updated.GetService<IDesignTimeModel>().Model;
        var operations = updated
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(
                snapshot.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
                target.GetRelationalModel()
            );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlServerMessagingSchema.VerifyOutboxTableAsync(connection, table, Token)
        );
        foreach (
            var step in updated.GetService<IMigrationsSqlGenerator>().Generate(operations, target)
        )
            await ExecuteAsync(connection, step.CommandText);

        await SqlServerMessagingSchema.VerifyOutboxTableAsync(connection, table, Token);
        await using var row = new SqlCommand("SELECT route_key FROM app.work", connection);
        Assert.Equal("orders", await row.ExecuteScalarAsync(Token));
    }

    // The operations that EF's differ finds between no model and this one, which is what
    // `dotnet ef migrations add` writes into a first migration. Each batch is one element.
    private static string[] MigrationSql(
        MappedDdl ddl,
        StorageTable table,
        Action<ModelConfigurationBuilder>? conventions = null
    )
    {
        using var context = MappingContext.Create(model => ddl.Map(model, table), conventions);
        return context
            .Database.GenerateCreateScript()
            .ReplaceLineEndings("\n")
            .Split("GO\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private async Task<SqlConnection> DatabaseAsync(params IEnumerable<string> batches)
    {
        var connection = new SqlConnection(await sqlServer.CreateDatabaseAsync(Token));
        await connection.OpenAsync(Token);
        foreach (string batch in batches)
            await ExecuteAsync(connection, batch);

        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<string[]> CatalogAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(Catalog, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var entries = new List<string>();
        do
        {
            while (await reader.ReadAsync(Token))
            {
                var fields = new object[reader.FieldCount];
                reader.GetValues(fields);
                entries.Add(string.Join(' ', fields));
            }
        } while (await reader.NextResultAsync(Token));

        Assert.NotEmpty(entries);
        return [.. entries.Order(StringComparer.Ordinal)];
    }
}
