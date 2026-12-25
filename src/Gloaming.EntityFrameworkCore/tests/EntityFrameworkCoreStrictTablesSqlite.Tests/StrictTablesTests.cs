using Gloaming.EntityFrameworkCore.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.StrictTablesSqlite.Tests;

// What UseSqliteStrictTables does to the application's migrations, and what it leaves alone.
public sealed class StrictTablesTests
{
    // How an earlier release's table differs from the mapping of today.
    private static readonly Dictionary<string, Action<EntityTypeBuilder>> Changes = new()
    {
        ["a column is dropped"] = older => older.Property<string>("Note").HasColumnName("note"),
        ["a column becomes optional"] = older => older.Property("Tenant").IsRequired(),
        ["a default changes"] = older => older.Property("Revision").HasDefaultValue(0L),
        ["a check is added"] = older => older.Metadata.RemoveCheckConstraint("ck_work_revision"),
    };

    public static TheoryData<string> Rebuilds => new(Changes.Keys);

    [Theory]
    [MemberData(nameof(Rebuilds))]
    public void StrictTable_RebuiltByAMigration_StaysStrictAndKeepsItsRows(string change)
    {
        Action<ModelBuilder> older = model => Changes[change](MappedTable.Configure(model));
        using var connection = TestDatabase.Create(older);
        AddRows(connection);

        string sql = connection.Upgrade(older, MappedTable.Map);

        Assert.Contains("ef_temp_work", sql, StringComparison.Ordinal);
        AssertUpgraded(connection);
    }

    [Fact]
    public void StrictTable_GivenAColumnByAMigration_StaysStrictAndIsNotRebuilt()
    {
        Action<ModelBuilder> newer = model =>
            MappedTable.Configure(model).Property<string>("Note").HasColumnName("note");
        using var connection = TestDatabase.Create(MappedTable.Map);
        AddRows(connection);

        string sql = connection.Upgrade(MappedTable.Map, newer);

        Assert.DoesNotContain("ef_temp_work", sql, StringComparison.Ordinal);
        AssertUpgraded(connection);
    }

    // The application's table is created and then rebuilt, beside a mapped one.
    [Fact]
    public void ApplicationTable_BesideAMappedOne_StaysAsEfWritesIt()
    {
        Action<ModelBuilder> older = model =>
        {
            MappedTable.Map(model);
            model.Entity<Note>().ToTable("notes");
        };
        Action<ModelBuilder> newer = model =>
        {
            older(model);
            model
                .Entity<Note>()
                .ToTable(table => table.HasCheckConstraint("ck_notes_text", "length(text) > 0"));
        };
        using var connection = TestDatabase.Create(older);
        Assert.Equal(["notes 0", "work 1"], connection.Read(TestDatabase.StrictTables));

        string sql = connection.Upgrade(older, newer);

        Assert.Contains("ef_temp_notes", sql, StringComparison.Ordinal);
        Assert.Equal(["notes 0", "work 1"], connection.Read(TestDatabase.StrictTables));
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
    public void TableOfAnotherSqlGenerator_IsNotStrict_UntilAMigrationRebuildsIt()
    {
        using var connection = TestDatabase.Create(
            Script(options =>
                options
                    .UseSqliteStrictTables()
                    .ReplaceService<IMigrationsSqlGenerator, ApplicationSqlGenerator>()
            )
        );
        AddRows(connection);
        Assert.Equal(["work 0"], connection.Read(TestDatabase.StrictTables));

        var migration = new MigrationBuilder("Microsoft.EntityFrameworkCore.Sqlite");
        migration.AlterTable("work");
        using var context = ApplicationContext.Create(
            MappedTable.Map,
            TestDatabase.UseStrictTables,
            connection
        );
        context.Run(migration.Operations);

        AssertUpgraded(connection);
    }

    private static string Script(Action<DbContextOptionsBuilder> configureOptions)
    {
        using var context = ApplicationContext.Create(MappedTable.Map, configureOptions);
        return context.Database.GenerateCreateScript();
    }

    private static void AddRows(SqliteConnection connection) =>
        connection.Execute(
            "INSERT INTO work (id, payload, tenant, revision) VALUES ('a', '{}', 't', 0), ('b', '[]', 'u', 3)"
        );

    private static void AssertUpgraded(SqliteConnection connection)
    {
        Assert.Equal(["work 1"], connection.Read(TestDatabase.StrictTables));
        Assert.Equal(
            ["a {} t 0", "b [] u 3"],
            connection.Read(
                "SELECT concat_ws(' ', id, payload, tenant, revision) FROM work ORDER BY id"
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
