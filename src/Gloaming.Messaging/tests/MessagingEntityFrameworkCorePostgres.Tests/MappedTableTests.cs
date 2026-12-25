using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Gloaming.Messaging.EntityFrameworkCorePostgres.Tests;

// The mapping and the DDL text describe the same tables. The verification finds what the mapping
// lacks; the catalog comparison also finds what it has in addition, and compares names.
public sealed class MappedTableTests(PostgreSqlFixture postgres)
{
    // Every relation, column, constraint and index of the schema, each as PostgreSQL prints it. The
    // order of the columns is left out: EF sorts them by name, and Gloaming's SQL names each one.
    private const string Catalog = """
        SELECT concat_ws(' ', 'relation', c.relkind, c.relname, c.relpersistence, c.reloptions)
        FROM pg_class c WHERE c.relnamespace = 'app'::regnamespace
        UNION ALL
        SELECT concat_ws(' ', 'column', c.relname, a.attname, format_type(a.atttypid, a.atttypmod),
            l.collname, a.attnotnull, pg_get_expr(d.adbin, d.adrelid), a.attidentity,
            a.attgenerated)
        FROM pg_class c
        JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0
        LEFT JOIN pg_collation l ON l.oid = a.attcollation
        LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE c.relnamespace = 'app'::regnamespace AND c.relkind = 'r'
        UNION ALL
        SELECT concat_ws(' ', 'constraint', k.conrelid::regclass, k.conname,
            pg_get_constraintdef(k.oid))
        FROM pg_constraint k WHERE k.connamespace = 'app'::regnamespace
        UNION ALL
        SELECT concat_ws(' ', 'index', pg_get_indexdef(i.indexrelid))
        FROM pg_index i JOIN pg_class c ON c.oid = i.indrelid
        WHERE c.relnamespace = 'app'::regnamespace
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Roles => new(MappedDdl.All.Select(ddl => ddl.Role));

    // A name of 63 bytes shortens every key and index name, and gives two inbox indexes the same
    // one.
    public static MatrixTheoryData<string, string> RolesAndNames =>
        new(
            MappedDdl.All.Select(ddl => ddl.Role),
            ["work", "Work \"in\" progress", string.Concat(Enumerable.Repeat("é", 31)) + "w"]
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
                "due intents",
                """
                Gloaming.DueIntent:app.work
                ScopeKey scope_key
                ScheduleId schedule_id
                OccurrenceId occurrence_id
                CausationId causation_id
                ClosedAt closed_at
                CorrelationId correlation_id
                DueAt due_at
                MessageId message_id
                MessageName message_name
                Payload payload
                RouteKey route_key
                SchemaVersion schema_version
                State state
                TenantKey tenant_key
                TraceParent trace_parent
                TraceState trace_state
                """
            },
            {
                "contributions",
                """
                Gloaming.ContributionSet:app.work
                ScopeKey scope_key
                WorkId work_id
                GenerationId generation_id
                Completion completion
                DueAt due_at
                Expected expected
                State state
                TimeoutOutcome timeout_outcome
                TimeoutSignal timeout_signal
                Gloaming.Contribution:app.parts
                ScopeKey scope_key
                WorkId work_id
                GenerationId generation_id
                ContributorId contributor_id
                Name name
                Payload payload
                SchemaVersion schema_version
                """
            },
            {
                "recurring intents",
                """
                Gloaming.RecurringIntent:app.work
                ScopeKey scope_key
                ScheduleId schedule_id
                GenerationId generation_id
                Definition definition
                Progress progress
                State state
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
        StorageTable first = new("app", "work"),
            second = new("app", "parts");
        using var context = MappingContext.Create(model =>
            MappedDdl.Of(role).Map(model, first, second)
        );
        var entities = context.GetService<IDesignTimeModel>().Model.GetEntityTypes();

        Assert.Equal(
            names.Split('\n'),
            entities
                .OrderByDescending(entity => entity.GetTableName() == first.Name)
                .SelectMany(entity =>
                    entity
                        .GetProperties()
                        .Select(property => $"{property.Name} {property.GetColumnName()}")
                        .Prepend(entity.Name)
                )
        );
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_WithANameLongerThan63Bytes_IsRejected(string role)
    {
        var ddl = MappedDdl.Of(role);
        string tooLong = new('é', 32);
        StorageTable second = new("app", "parts");

        Assert.Throws<ArgumentException>(() => ddl.Map(new(), new(tooLong, "work"), second));
        Assert.Throws<ArgumentException>(() => ddl.Map(new(), new("app", tooLong), second));
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task MappedTable_CreatedByAMigration_PassesVerification(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("app", "work"),
            second = new("app", "parts");
        await using var connection = await DatabaseAsync(MigrationSql(ddl, first, second));

        await ddl.Verify(connection, first, second, Token);
    }

    [Theory]
    [MemberData(nameof(RolesAndNames))]
    public async Task MappedTable_CreatedByAMigration_HasExactlyTheCatalogOfTheDdlText(
        string role,
        string name
    )
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("app", name),
            second = new("app", "p" + name[1..]);
        await using var mapped = await DatabaseAsync(MigrationSql(ddl, first, second));
        await using var written = await DatabaseAsync(
            "CREATE SCHEMA app;" + ddl.Text(first, second)
        );

        Assert.Equal(await CatalogAsync(written), await CatalogAsync(mapped));
    }

    [Theory]
    [MemberData(nameof(RolesAndNames))]
    public void MappedTable_MappedTwice_GivesTheSameMigration(string role, string name)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("app", name),
            second = new("app", "p" + name[1..]);

        Assert.Equal(
            MigrationSql(ddl, first, second),
            MigrationSql(ddl with { Map = ddl.Map + ddl.Map }, first, second)
        );
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_InAContextWithConventionsForItsTypes_GivesTheSameMigration(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("app", "work"),
            second = new("app", "parts");

        Assert.Equal(
            MigrationSql(ddl, first, second),
            MigrationSql(ddl, first, second, conventions =>
            {
                conventions.Properties<string>().UseCollation("und-x-icu");
                conventions.Properties<DateTimeOffset>().HavePrecision(3);
                conventions.Properties<Guid>().HaveConversion<string>();
            })
        );
    }

    // The README's steps for an application that has the tables. An older release, which names one
    // column differently, wrote the table as DDL text. The application then maps it and empties the
    // first migration, which leaves that release's model as the snapshot and runs nothing.
    [Fact]
    public async Task MappedTable_AddedAfterTheDdlTextCreatedIt_IsAlteredInPlaceByTheNextMigration()
    {
        StorageTable table = new("app", "work");
        string older = PostgresMessagingSchema
            .CreateOutboxTableSql(table)
            .Replace("route_key", "destination");
        await using var connection = await DatabaseAsync(
            $"""
            CREATE SCHEMA app;
            {older}
            INSERT INTO app.work
                (message_id, destination, message_name, schema_version, payload, attempts)
            VALUES (gen_random_uuid(), 'orders', 'order-placed', 1, '[]', 0);
            """
        );
        using var snapshot = MappingContext.Create(model =>
        {
            var outbox = model
                .ConfigurePostgresOutboxTable(table)
                .Entity("Gloaming.Outbox:app.work");
            outbox.Property("RouteKey").HasColumnName("destination");
            foreach (var index in outbox.Metadata.GetIndexes())
                index.SetDatabaseName(index.GetDatabaseName()!.Replace("route_key", "destination"));
        });
        using var updated = MappingContext.Create(model =>
            model.ConfigurePostgresOutboxTable(table)
        );
        var target = updated.GetService<IDesignTimeModel>().Model;
        var operations = updated
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(
                snapshot.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
                target.GetRelationalModel()
            );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMessagingSchema.VerifyOutboxTableAsync(connection, table, Token)
        );
        foreach (
            var step in updated.GetService<IMigrationsSqlGenerator>().Generate(operations, target)
        )
        {
            await using var command = new NpgsqlCommand(step.CommandText, connection);
            await command.ExecuteNonQueryAsync(Token);
        }

        await PostgresMessagingSchema.VerifyOutboxTableAsync(connection, table, Token);
        await using var row = new NpgsqlCommand("SELECT route_key FROM app.work", connection);
        Assert.Equal("orders", await row.ExecuteScalarAsync(Token));
    }

    // The operations that EF's differ finds between no model and this one, which is what
    // `dotnet ef migrations add` writes into a first migration.
    private static string MigrationSql(
        MappedDdl ddl,
        StorageTable first,
        StorageTable second,
        Action<ModelConfigurationBuilder>? conventions = null
    )
    {
        using var context = MappingContext.Create(
            model => ddl.Map(model, first, second),
            conventions
        );
        return context.Database.GenerateCreateScript();
    }

    private async Task<NpgsqlConnection> DatabaseAsync(string sql)
    {
        var connection = new NpgsqlConnection(await postgres.CreateDatabaseAsync(Token));
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
        return connection;
    }

    private static async Task<string[]> CatalogAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(Catalog, connection);
        await using var reader = await command.ExecuteReaderAsync(Token);
        var entries = new List<string>();
        while (await reader.ReadAsync(Token))
            entries.Add(reader.GetString(0));

        Assert.NotEmpty(entries);
        return [.. entries.Order(StringComparer.Ordinal)];
    }
}
