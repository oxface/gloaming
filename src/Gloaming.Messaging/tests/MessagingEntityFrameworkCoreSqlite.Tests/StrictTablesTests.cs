using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// What UseSqliteStrictTables does to the application's migrations, and what it leaves alone.
public sealed class StrictTablesTests
{
    private const string StrictTables = """
        SELECT name || ' ' || strict FROM pragma_table_list
        WHERE schema = 'main' AND name NOT LIKE 'sqlite\_%' ESCAPE '\' ORDER BY name
        """;

    // Identifiers in the form of the stores, the only one that the tables accept.
    private const string FirstId = "b7ad6b71-6920-4331-8c5b-1f0e2d3c4b5a";
    private const string SecondId = "0af76519-16cd-43dd-8448-eb211c80319c";

    private static readonly StorageTable Outbox = new("main", "work");

    // How an earlier release's outbox differs from the mapping of today.
    private static readonly Dictionary<string, Action<EntityTypeBuilder>> Changes = new()
    {
        ["a column is dropped"] = older =>
            older.Property<string>("Note").HasColumnName("note").HasColumnType("TEXT"),
        ["a column becomes optional"] = older => older.Property("TenantKey").IsRequired(),
        ["a default changes"] = older => older.Property("Revision").HasDefaultValue(1L),
        ["a check is added"] = older => older.Metadata.RemoveCheckConstraint("ck_outbox_lease"),
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Rebuilds => new(Changes.Keys);

    [Theory]
    [MemberData(nameof(Rebuilds))]
    public async Task StrictTable_RebuiltByAMigration_PassesVerificationWithItsRows(string change)
    {
        Action<ModelBuilder> older = model =>
            Changes[change]
                (model.ConfigureSqliteOutboxTable(Outbox).Entity("Gloaming.Outbox:main.work"));
        await using var connection = Create(older);
        AddRows(connection);

        string sql = connection.Upgrade(older, MapOutbox);

        Assert.Contains("ef_temp_work", sql, StringComparison.Ordinal);
        await AssertUpgradedAsync(connection);
    }

    [Fact]
    public async Task StrictTable_GivenAColumnByAMigration_PassesVerificationWithItsRowsAndIsNotRebuilt()
    {
        Action<ModelBuilder> older = model =>
        {
            var outbox = model
                .ConfigureSqliteOutboxTable(Outbox)
                .Entity("Gloaming.Outbox:main.work")
                .Metadata;
            outbox.RemoveProperty(outbox.FindProperty("TraceState")!);
        };
        await using var connection = Create(older);
        AddRows(connection);

        string sql = connection.Upgrade(older, MapOutbox);

        Assert.DoesNotContain("ef_temp_work", sql, StringComparison.Ordinal);
        await AssertUpgradedAsync(connection);
    }

    [Fact]
    public async Task ContributionSets_RebuiltByAMigration_PassVerificationWithTheirContributions()
    {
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
        await using var connection = Create(older);
        connection.Execute(
            $$"""
            INSERT INTO sets (scope_key, work_id, generation_id, expected, completion, state)
            VALUES ('s', '{{FirstId}}', '{{SecondId}}', '[]', '{}', 1);
            INSERT INTO parts
                (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
            VALUES ('s', '{{FirstId}}', '{{SecondId}}', 'c', 'n', 1, '{}');
            """
        );

        connection.Upgrade(older, newer);

        await SqliteMessagingSchema.VerifyContributionTablesAsync(connection, sets, parts, Token);
        Assert.Equal(
            [$"s {FirstId} {SecondId} c"],
            connection.Read(
                """
                SELECT concat_ws(' ', scope_key, work_id, generation_id, contributor_id)
                FROM sets JOIN parts USING (scope_key, work_id, generation_id)
                """
            )
        );
    }

    // The application's table is created and then rebuilt, beside a mapped one.
    [Fact]
    public void ApplicationTable_BesideAMappedOne_StaysAsEfWritesIt()
    {
        Action<ModelBuilder> older = model =>
            model.ConfigureSqliteOutboxTable(Outbox).Entity<Note>().ToTable("notes");
        Action<ModelBuilder> newer = model =>
        {
            older(model);
            model
                .Entity<Note>()
                .ToTable(table => table.HasCheckConstraint("ck_notes_text", "length(text) > 0"));
        };
        using var connection = Create(older);
        Assert.Equal(["notes 0", "work 1"], connection.Read(StrictTables));

        string sql = connection.Upgrade(older, newer);

        Assert.Contains("ef_temp_notes", sql, StringComparison.Ordinal);
        Assert.Equal(["notes 0", "work 1"], connection.Read(StrictTables));
    }

    [Fact]
    public void UseSqliteStrictTables_CalledTwice_GivesTheSameMigration()
    {
        Assert.Equal(
            Script(options => options.UseSqliteStrictTables()),
            Script(options => options.UseSqliteStrictTables().UseSqliteStrictTables())
        );
    }

    // EF keeps one replacement for a service.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UseSqliteStrictTables_BesideAReplacementByTheApplication_LeavesOnlyTheLastOne(
        bool applicationIsLast
    )
    {
        string script = Script(options =>
        {
            if (!applicationIsLast)
                options.ReplaceService<IMigrationsSqlGenerator, ApplicationSqlGenerator>();

            options.UseSqliteStrictTables();
            if (applicationIsLast)
                options.ReplaceService<IMigrationsSqlGenerator, ApplicationSqlGenerator>();
        });

        Assert.Equal(
            applicationIsLast,
            script.Contains("-- application", StringComparison.Ordinal)
        );
        Assert.Equal(!applicationIsLast, script.Contains(") STRICT;", StringComparison.Ordinal));
    }

    [Fact]
    public void UseSqliteStrictTables_WithAnInternalServiceProviderOfTheApplication_IsRejectedByEf()
    {
        using var provider = new ServiceCollection()
            .AddEntityFrameworkSqlite()
            .BuildServiceProvider();

        var failure = Assert.Throws<InvalidOperationException>(() =>
            Script(options =>
                options
                    .EnableServiceProviderCaching()
                    .UseInternalServiceProvider(provider)
                    .UseSqliteStrictTables()
            )
        );

        Assert.Contains("UseInternalServiceProvider", failure.Message, StringComparison.Ordinal);
    }

    // The application's own generator, registered last, does not write STRICT. EF itself reports
    // nothing. The repair is the README's: an empty migration that alters the table makes EF
    // rebuild it.
    [Fact]
    public async Task TableOfAnotherSqlGenerator_FailsVerification_UntilAMigrationRebuildsIt()
    {
        await using var connection = TestDatabase.Create(
            Script(options =>
                options
                    .UseSqliteStrictTables()
                    .ReplaceService<IMigrationsSqlGenerator, ApplicationSqlGenerator>()
            )
        );
        AddRows(connection);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqliteMessagingSchema.VerifyOutboxTableAsync(connection, Outbox, Token)
        );
        Assert.Contains("STRICT", failure.Message, StringComparison.Ordinal);

        var migration = new MigrationBuilder("Microsoft.EntityFrameworkCore.Sqlite");
        migration.AlterTable("work");
        using var context = MappingContext.Create(MapOutbox, connection);
        context.Run(migration.Operations);

        await AssertUpgradedAsync(connection);
    }

    private static void MapOutbox(ModelBuilder model) => model.ConfigureSqliteOutboxTable(Outbox);

    private static SqliteConnection Create(Action<ModelBuilder> configure)
    {
        using var context = MappingContext.Create(configure);
        return TestDatabase.Create(context.Database.GenerateCreateScript());
    }

    private static string Script(Action<DbContextOptionsBuilder> configureOptions)
    {
        using var context = MappingContext.Create(MapOutbox, configureOptions);
        return context.Database.GenerateCreateScript();
    }

    private static void AddRows(SqliteConnection connection) =>
        connection.Execute(
            $$"""
            INSERT INTO work
                (message_id, route_key, message_name, schema_version, payload, tenant_key, attempts)
            VALUES ('{{FirstId}}', 'orders', 'placed', 1, '{}', 't', 0),
                ('{{SecondId}}', 'orders', 'shipped', 2, '[]', 'u', 3);
            """
        );

    private static async Task AssertUpgradedAsync(SqliteConnection connection)
    {
        await SqliteMessagingSchema.VerifyOutboxTableAsync(connection, Outbox, Token);
        Assert.Equal(
            [$"{FirstId} orders placed 1 {{}} t 0", $"{SecondId} orders shipped 2 [] u 3"],
            connection.Read(
                """
                SELECT concat_ws(' ', message_id, route_key, message_name, schema_version, payload,
                    tenant_key, attempts)
                FROM work ORDER BY rowid
                """
            )
        );
    }

    private sealed class Note
    {
        public int Id { get; init; }

        public required string Text { get; init; }
    }

    private sealed class ApplicationSqlGenerator(
        MigrationsSqlGeneratorDependencies dependencies,
        IRelationalAnnotationProvider annotations
    ) : SqliteMigrationsSqlGenerator(dependencies, annotations)
    {
        protected override void Generate(
            CreateTableOperation operation,
            IModel? model,
            MigrationCommandListBuilder builder,
            bool terminate = true
        )
        {
            builder.AppendLine("-- application");
            base.Generate(operation, model, builder, terminate);
        }
    }
}
