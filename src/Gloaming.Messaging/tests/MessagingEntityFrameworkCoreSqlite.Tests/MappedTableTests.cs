using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// The mapping and the DDL text describe the same tables. The verification finds what the mapping
// lacks; the catalog comparison also finds what it has in addition, and compares names.
public sealed class MappedTableTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Roles => new(MappedDdl.All.Select(ddl => ddl.Role));

    public static MatrixTheoryData<string, string> RolesAndNames =>
        new(
            MappedDdl.All.Select(ddl => ddl.Role),
            ["work", "Work \"in\" progress, it's [a] `n\u00e4me`", new string('w', 200)]
        );

    // Each entity with its mark, and each of its properties beside the column. The consumer's
    // snapshot stores these names, so a line changes only in its second half, when a column is
    // renamed.
    public static TheoryData<string, string> Names =>
        new()
        {
            {
                "outbox",
                """
                Gloaming.Outbox:main.work Gloaming:SqliteStrict True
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
                Gloaming.Inbox:main.work Gloaming:SqliteStrict True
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
                Gloaming.DueIntent:main.work Gloaming:SqliteStrict True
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
                Gloaming.ContributionSet:main.work Gloaming:SqliteStrict True
                ScopeKey scope_key
                WorkId work_id
                GenerationId generation_id
                Completion completion
                DueAt due_at
                Expected expected
                State state
                TimeoutOutcome timeout_outcome
                TimeoutSignal timeout_signal
                Gloaming.Contribution:main.parts Gloaming:SqliteStrict True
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
                Gloaming.RecurringIntent:main.work Gloaming:SqliteStrict True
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
                Gloaming.Workflow:main.work Gloaming:SqliteStrict True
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
        StorageTable first = new("main", "work"),
            second = new("main", "parts");
        // SQLite ignores the case of a schema, and a snapshot always stores main.
        using var context = MappingContext.Create(model =>
            MappedDdl.Of(role).Map(model, new("MAIN", first.Name), second)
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
                        .Prepend($"{entity.Name} {Assert.Single(Marks(entity))}")
                )
        );
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_InAnotherDatabaseOrUnderAReservedName_IsRejected(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable second = new("main", "parts");

        Assert.Throws<ArgumentException>(() => ddl.Map(new(), new("app", "work"), second));
        Assert.Throws<ArgumentException>(() => ddl.Map(new(), new("main", "SQLite_work"), second));
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_InAContextWithoutUseSqliteStrictTables_IsRejected(string role)
    {
        StorageTable first = new("main", "work"),
            second = new("main", "parts");
        using var context = MappingContext.Create(
            model => MappedDdl.Of(role).Map(model, first, second),
            _ => { }
        );

        var failure = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("UseSqliteStrictTables()", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task MappedTable_CreatedByAMigration_PassesVerification(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("main", "work"),
            second = new("main", "parts");
        await using var connection = TestDatabase.Create(MigrationSql(ddl, first, second));

        await ddl.Verify(connection, first, second, Token);
    }

    [Theory]
    [MemberData(nameof(RolesAndNames))]
    public void MappedTable_CreatedByAMigration_HasExactlyTheCatalogOfTheDdlText(
        string role,
        string name
    )
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("main", name),
            second = new("main", "p" + name[1..]);
        using var mapped = TestDatabase.Create(MigrationSql(ddl, first, second));
        using var written = TestDatabase.Create(ddl.Text(first, second));

        Assert.Equal(Catalog.Read(written), Catalog.Read(mapped));
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_MappedTwice_GivesTheSameMigration(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("main", "work"),
            second = new("main", "parts");

        Assert.Equal(
            MigrationSql(ddl, first, second),
            MigrationSql(ddl with { Map = ddl.Map + ddl.Map }, first, second)
        );
    }

    // On SQLite each of these differences would be a rebuild of the table.
    [Theory]
    [MemberData(nameof(Roles))]
    public void MappedTable_InAContextWithConventionsForItsTypes_GivesTheSameMigration(string role)
    {
        var ddl = MappedDdl.Of(role);
        StorageTable first = new("main", "work"),
            second = new("main", "parts");

        Assert.Empty(
            TestDatabase.Differences(
                model => ddl.Map(model, first, second),
                model => ddl.Map(model, first, second),
                conventions =>
                {
                    conventions
                        .Properties<string>()
                        .UseCollation("NOCASE")
                        .HaveMaxLength(200)
                        .AreUnicode(false)
                        .AreFixedLength()
                        .HaveColumnType("BLOB");
                    conventions
                        .Properties<int>()
                        .HaveConversion<string>()
                        .HaveColumnType("TEXT")
                        .HavePrecision(9, 1);
                    conventions
                        .Properties<long>()
                        .HaveConversion<string>()
                        .HaveColumnType("TEXT")
                        .HavePrecision(9, 1);
                }
            )
        );
    }

    // The README's steps for an application that has the tables. An older release, which names one
    // column differently and has a check less, wrote the table as DDL text. The application then
    // maps it and empties the first migration, which leaves that release's model as the snapshot
    // and runs nothing.
    [Fact]
    public async Task MappedTable_AddedAfterTheDdlTextCreatedIt_IsAlteredWithItsRowsByTheNextMigration()
    {
        StorageTable table = new("main", "work");
        string older = SqliteMessagingSchema
            .CreateOutboxTableSql(table)
            .Replace("route_key", "destination")
            .Replace("CONSTRAINT ck_outbox_schema CHECK (schema_version > 0)", "CHECK (1)");
        await using var connection = TestDatabase.Create(
            $"""
            {older}
            INSERT INTO work
                (message_id, destination, message_name, schema_version, payload, attempts)
            VALUES ('0af76519-16cd-43dd-8448-eb211c80319c', 'orders', 'order-placed', 1, '[]', 0);
            """
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqliteMessagingSchema.VerifyOutboxTableAsync(connection, table, Token)
        );

        connection.Upgrade(
            snapshot =>
            {
                var outbox = snapshot
                    .ConfigureSqliteOutboxTable(table)
                    .Entity("Gloaming.Outbox:main.work");
                outbox.Property("RouteKey").HasColumnName("destination");
                outbox.Metadata.RemoveCheckConstraint("ck_outbox_schema");
            },
            model => model.ConfigureSqliteOutboxTable(table)
        );

        await SqliteMessagingSchema.VerifyOutboxTableAsync(connection, table, Token);
        Assert.Equal(["orders"], connection.Read("SELECT route_key FROM work"));
    }

    // EF drops the old table of the sets, to which the contributions refer.
    [Fact]
    public async Task ContributionSets_RebuiltByAMigration_PassVerificationWithTheirContributions()
    {
        const string workId = "b7ad6b71-6920-4331-8c5b-1f0e2d3c4b5a";
        const string generationId = "0af76519-16cd-43dd-8448-eb211c80319c";
        StorageTable sets = new("main", "sets"),
            parts = new("main", "parts");
        Action<ModelBuilder> newer = model => model.ConfigureSqliteContributionTables(sets, parts);
        Action<ModelBuilder> older = model =>
        {
            newer(model);
            model
                .Entity("Gloaming.ContributionSet:main.sets")
                .Metadata.RemoveCheckConstraint("ck_contribution_set_state");
        };
        using var context = MappingContext.Create(older);
        await using var connection = TestDatabase.Create(context.Database.GenerateCreateScript());
        connection.Execute(
            $$"""
            INSERT INTO sets (scope_key, work_id, generation_id, expected, completion, state)
            VALUES ('s', '{{workId}}', '{{generationId}}', '[]', '{}', 1);
            INSERT INTO parts
                (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
            VALUES ('s', '{{workId}}', '{{generationId}}', 'c', 'n', 1, '{}');
            """
        );

        connection.Upgrade(older, newer);

        await SqliteMessagingSchema.VerifyContributionTablesAsync(connection, sets, parts, Token);
        Assert.Equal(
            [$"s {workId} {generationId} c"],
            connection.Read(
                """
                SELECT concat_ws(' ', scope_key, work_id, generation_id, contributor_id)
                FROM sets JOIN parts USING (scope_key, work_id, generation_id)
                """
            )
        );
    }

    private static IEnumerable<string> Marks(IEntityType entity) =>
        entity
            .GetAnnotations()
            .Where(annotation => annotation.Name.StartsWith("Gloaming:", StringComparison.Ordinal))
            .Select(annotation => $"{annotation.Name} {annotation.Value}");

    // The operations that EF's differ finds between no model and this one, which is what
    // `dotnet ef migrations add` writes into a first migration.
    private static string MigrationSql(MappedDdl ddl, StorageTable first, StorageTable second)
    {
        using var context = MappingContext.Create(model => ddl.Map(model, first, second));
        return context.Database.GenerateCreateScript();
    }
}
