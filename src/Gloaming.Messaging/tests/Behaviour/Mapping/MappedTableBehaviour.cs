using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Gloaming.Messaging.MappingBehaviour;

// The mapping of each Messaging table and the storage package's DDL text describe the same table.
// The verification finds what the mapping lacks; the catalog comparison also finds what it has in
// addition, and compares names. Each case checks every table of the package, and a failure names
// the table's role.
public abstract partial class MappedTableBehaviour(MappedTableHarness harness)
{
    // For the cases of one database only.
    protected IReadOnlyList<MappedDdl> Tables => harness.Tables;

    // Each entity, and each of its properties beside the column. The consumer's snapshot stores
    // these names, so a line changes only in its second half, when a column is renamed.
    private static readonly Dictionary<string, string> SnapshotNames = new()
    {
        [MappedDdl.Outbox] = """
            Gloaming.Outbox:schema.work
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
            """,
        [MappedDdl.Inbox] = """
            Gloaming.Inbox:schema.work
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
            """,
        [MappedDdl.DueIntents] = """
            Gloaming.DueIntent:schema.work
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
            """,
        [MappedDdl.Contributions] = """
            Gloaming.ContributionSet:schema.work
            ScopeKey scope_key
            WorkId work_id
            GenerationId generation_id
            ClosedAt closed_at
            Completion completion
            DueAt due_at
            Expected expected
            State state
            TimeoutOutcome timeout_outcome
            TimeoutSignal timeout_signal
            Gloaming.Contribution:schema.parts
            ScopeKey scope_key
            WorkId work_id
            GenerationId generation_id
            ContributorId contributor_id
            Name name
            Payload payload
            SchemaVersion schema_version
            """,
        [MappedDdl.RecurringIntents] = """
            Gloaming.RecurringIntent:schema.work
            ScopeKey scope_key
            ScheduleId schedule_id
            GenerationId generation_id
            Definition definition
            Progress progress
            State state
            StoppedAt stopped_at
            """,
        [MappedDdl.Workflows] = """
            Gloaming.Workflow:schema.work
            WorkflowType workflow_type
            Id id
            CompletedAt completed_at
            ContinuationName continuation_name
            DefinitionVersion definition_version
            InitialInput initial_input
            Operations operations
            PendingCommandId pending_command_id
            State state
            Status status
            TenantKey tenant_key
            Version version
            """,
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void MappedTable_InTheModel_HasTheNamesThatSnapshotsStore() =>
        AssertEveryRole(ddl =>
        {
            var first = Table("work");
            using var context = harness.Context(model => ddl.Map(model, first, Table("parts")));

            Assert.Equal(
                SnapshotNames[ddl.Role].Split('\n'),
                DesignTimeModel(context)
                    .GetEntityTypes()
                    .OrderByDescending(entity => entity.GetTableName() == first.Name)
                    .SelectMany(entity =>
                        entity
                            .GetProperties()
                            .Select(property => $"{property.Name} {property.GetColumnName()}")
                            .Prepend(entity.Name.Replace($":{harness.Schema}.", ":schema."))
                    )
            );
        });

    [Fact]
    public void MappedTable_WithANameTheDatabaseDoesNotKeep_IsRejected() =>
        AssertEveryRole(ddl =>
        {
            Assert.NotEmpty(harness.RejectedTables);
            Assert.All(harness.RejectedTables, rejected =>
                Assert.Throws<ArgumentException>(() => ddl.Map(new(), rejected, Table("parts")))
            );
        });

    // The migration runs first, so it also creates the schema.
    [Fact]
    public async Task MappedTable_CreatedByAMigration_PassesVerificationWithExactlyTheCatalogOfTheDdlText()
    {
        await using var connection = await harness.DatabaseAsync(Token);
        Assert.NotEmpty(NamedTables);
        await Assert.AllAsync(NamedTables, async table =>
        {
            var (ddl, name) = table;
            StorageTable first = Table(name),
                second = Table("p" + name[1..]);

            string[] mapped = await CreatedCatalogAsync(async () =>
            {
                await MigrateAsync(connection, null, model => ddl.Map(model, first, second));
                await ddl.Verify(connection, first, second, Token);
            });
            string[] written = await CreatedCatalogAsync(() =>
                ExecuteAsync(connection, ddl.Text(first, second))
            );

            Assert.Equal(written, mapped);

            // The next table takes the same names, so these go even when their creation fails.
            async Task<string[]> CreatedCatalogAsync(Func<Task> create)
            {
                try
                {
                    await create();
                    return await CatalogAsync(connection);
                }
                finally
                {
                    await DropAsync(connection, first, second);
                }
            }
        });
    }

    // Each module has a context of its own, so EF cannot see that a name is taken.
    [Fact]
    public async Task MappedTables_OfSeveralModulesInOneSchema_AreAllCreated()
    {
        string[] modules = ["billing", "sales"];
        await using var connection = await harness.DatabaseAsync(Token);

        foreach (string module in modules)
            await AssertEveryRoleAsync(ddl =>
                MigrateAsync(connection, null, model =>
                    ddl.Map(model, Table($"{module}_{ddl.Role}"), Table($"{module}_parts"))
                )
            );

        foreach (string module in modules)
            await AssertEveryRoleAsync(ddl =>
                ddl.Verify(
                    connection,
                    Table($"{module}_{ddl.Role}"),
                    Table($"{module}_parts"),
                    Token
                )
            );
    }

    [Fact]
    public void MappedTable_MappedTwice_GivesTheSameMigration()
    {
        Assert.NotEmpty(NamedTables);
        Assert.All(NamedTables, table =>
        {
            var (ddl, name) = table;
            Action<ModelBuilder> map = model => ddl.Map(model, Table(name), Table("p" + name[1..]));

            AssertTheSameMigration(map, map + map);
        });
    }

    [Fact]
    public void MappedTable_InAContextWithConventionsForItsTypes_GivesTheSameMigration() =>
        AssertEveryRole(ddl =>
        {
            Action<ModelBuilder> map = model => ddl.Map(model, Table("work"), Table("parts"));

            AssertTheSameMigration(
                map,
                model =>
                {
                    harness.ConfigureEveryProperty(model);
                    map(model);
                },
                conventions =>
                {
                    conventions
                        .Properties<string>()
                        .UseCollation("another")
                        .HaveMaxLength(200)
                        .AreUnicode(false)
                        .AreFixedLength()
                        .HaveColumnType("another");
                    conventions
                        .Properties<Guid>()
                        .HaveConversion<string>()
                        .HaveMaxLength(200)
                        .HaveColumnType("another");
                    conventions
                        .Properties<DateTimeOffset>()
                        .HaveConversion<string>()
                        .HavePrecision(3)
                        .HaveColumnType("another");
                    conventions
                        .Properties<int>()
                        .HaveConversion<string>()
                        .HavePrecision(9, 1)
                        .HaveColumnType("another");
                    conventions
                        .Properties<long>()
                        .HaveConversion<string>()
                        .HavePrecision(9, 1)
                        .HaveColumnType("another");
                }
            );
        });

    // The mapping guide's steps for an application that has the tables. An older release, which
    // names one column differently, has another check and gives another default, wrote the table as
    // DDL text. The application then maps it and empties the first migration, which leaves that
    // release's model as the snapshot and runs nothing.
    [Fact]
    public async Task MappedTable_AddedAfterTheDdlTextCreatedIt_IsAlteredWithItsRowsByTheNextMigration()
    {
        var outbox = harness.Tables.Single(ddl => ddl.Role == MappedDdl.Outbox);
        StorageTable table = Table("work"),
            unused = Table("parts");
        string quoted = harness.Database.Table(table.Schema, table.Name);
        string text = outbox.Text(table, unused);
        // A replacement that finds nothing would compare the table with itself.
        Assert.Matches(RevisionDefault(), text);
        Assert.Contains("route_key", text, StringComparison.Ordinal);
        Assert.Contains("schema_version > 0", text, StringComparison.Ordinal);
        string older = RevisionDefault()
            .Replace(text, "${column}1")
            .Replace("route_key", "destination", StringComparison.Ordinal)
            .Replace("schema_version > 0", "schema_version >= 0", StringComparison.Ordinal);
        await using var connection = await harness.DatabaseAsync(Token);
        // Only the schema of the first migration.
        await MigrateAsync(connection, null, model => outbox.Map(model, table, unused));
        await DropAsync(connection, table, unused);
        await ExecuteAsync(connection, older);
        await ExecuteAsync(
            connection,
            $"""
            INSERT INTO {quoted}
                (message_id, destination, message_name, schema_version, payload, attempts)
            VALUES ('0af76519-16cd-43dd-8448-eb211c80319c', 'orders', 'order-placed', 1, '[]', 0)
            """
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            outbox.Verify(connection, table, unused, Token)
        );

        await MigrateAsync(
            connection,
            snapshot =>
            {
                outbox.Map(snapshot, table, unused);
                var row = snapshot.Entity($"Gloaming.Outbox:{table.Schema}.{table.Name}");
                row.Property("RouteKey").HasColumnName("destination");
                var revision = row.Property("Revision");
                revision.Metadata.RemoveAnnotation(RelationalAnnotationNames.DefaultValue);
                revision.HasDefaultValueSql("1");
                foreach (var index in row.Metadata.GetIndexes())
                    index.SetDatabaseName(
                        index
                            .GetDatabaseName()!
                            .Replace("route_key", "destination", StringComparison.Ordinal)
                    );
                var check = row
                    .Metadata.GetCheckConstraints()
                    .Single(check => check.Sql == "schema_version > 0");
                row.Metadata.RemoveCheckConstraint(check.ModelName);
                row.ToTable(work =>
                    work.HasCheckConstraint(check.ModelName, "schema_version >= 0")
                );
            },
            model => outbox.Map(model, table, unused)
        );

        await outbox.Verify(connection, table, unused, Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT route_key FROM {quoted}";
        Assert.Equal("orders", await command.ExecuteScalarAsync(Token));
    }

    [GeneratedRegex(@"(?<column>\brevision \w+ NOT NULL[^,]* DEFAULT )0")]
    private static partial Regex RevisionDefault();

    private StorageTable Table(string name) => new(harness.Schema, name);

    // Every table of the package under every name. A failure names both.
    private IEnumerable<(MappedDdl Ddl, string Name)> NamedTables =>
        harness.Tables.SelectMany(ddl =>
            harness.TableNames.Prepend("work").Select(name => (ddl, name))
        );

    private void AssertEveryRole(Action<MappedDdl> assert)
    {
        Assert.NotEmpty(harness.Tables);
        Assert.All(harness.Tables, assert);
    }

    private async Task AssertEveryRoleAsync(Func<MappedDdl, Task> assert)
    {
        Assert.NotEmpty(harness.Tables);
        await Assert.AllAsync(harness.Tables, assert);
    }

    // Compares the first migrations of the two models, and what `dotnet ef migrations add` would
    // write between them. On SQLite every such difference is a rebuild of the table.
    private void AssertTheSameMigration(
        Action<ModelBuilder> plain,
        Action<ModelBuilder> other,
        Action<ModelConfigurationBuilder>? conventions = null
    )
    {
        using var expected = harness.Context(plain);
        using var actual = harness.Context(other, conventions);

        Assert.Equal(
            expected.Database.GenerateCreateScript(),
            actual.Database.GenerateCreateScript()
        );
        Assert.Empty(Differences(expected, actual));
    }

    private async Task MigrateAsync(
        DbConnection connection,
        Action<ModelBuilder>? snapshot,
        Action<ModelBuilder> configure
    )
    {
        using var older = snapshot is null ? null : harness.Context(snapshot);
        using var newer = harness.Context(configure);
        foreach (
            var step in newer
                .GetService<IMigrationsSqlGenerator>()
                .Generate(Differences(older, newer), DesignTimeModel(newer))
        )
            await ExecuteAsync(connection, step.CommandText);
    }

    // The operations that EF's differ finds between two models, or between none and one, are what
    // `dotnet ef migrations add` writes into a migration.
    private static IReadOnlyList<MigrationOperation> Differences(
        MappingContext? older,
        MappingContext newer
    ) =>
        newer
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(
                older is null ? null : DesignTimeModel(older).GetRelationalModel(),
                DesignTimeModel(newer).GetRelationalModel()
            );

    private static IModel DesignTimeModel(DbContext context) =>
        context.GetService<IDesignTimeModel>().Model;

    // The second table refers to the first.
    private async Task DropAsync(DbConnection connection, StorageTable first, StorageTable second)
    {
        foreach (var table in new[] { second, first })
            await ExecuteAsync(
                connection,
                $"DROP TABLE IF EXISTS {harness.Database.Table(table.Schema, table.Name)}"
            );
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private async Task<string[]> CatalogAsync(DbConnection connection)
    {
        var entries = await harness.CatalogAsync(connection, Token);
        Assert.NotEmpty(entries);
        return [.. entries.Order(StringComparer.Ordinal)];
    }
}
