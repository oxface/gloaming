using System.Reflection;
using System.Text.RegularExpressions;
using Gloaming.EntityFrameworkCore.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.StrictTablesSqlite.Tests;

// A marked table refuses a context without UseSqliteStrictTables. It learns of the call from a mark
// on the model, which must be there in every context with the call and in no migration.
public sealed partial class StrictTablesCallTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void MarkedTable_InAContextWithoutUseSqliteStrictTables_IsRejected()
    {
        using var context = ApplicationContext.Create(MappedTable.Map, _ => { });

        var failure = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.StartsWith(
            "Call UseSqliteStrictTables() after UseSqlite(...)",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    // EF keeps the model of a context type, so the first context must not vouch for the second.
    [Fact]
    public void MarkedTable_InAContextWithoutTheCallAfterOneWithIt_IsRejected()
    {
        using var with = SharedModelContext.Create(options => options.UseSqliteStrictTables());
        using var without = SharedModelContext.Create(_ => { });

        Assert.NotNull(with.Model);
        Assert.Throws<InvalidOperationException>(() => without.Model);
    }

    // What `dotnet ef migrations add` does before it writes its files.
    [Fact]
    public void MigrationsAdd_WithoutUseSqliteStrictTables_IsRejected()
    {
        using var context = SharedModelContext.Create(_ => { });

        var failure = Assert.Throws<InvalidOperationException>(() => AddMigration(context));

        Assert.Contains("UseSqliteStrictTables()", failure.Message, StringComparison.Ordinal);
    }

    // A migration keeps the mark of the table for good, so its name never changes.
    [Fact]
    public void MigrationsAdd_WithUseSqliteStrictTables_StoresOnlyTheMarkOfTheTable()
    {
        using var context = SharedModelContext.Create(options => options.UseSqliteStrictTables());

        var migration = AddMigration(context);

        Assert.Contains("CreateTable", migration.MigrationCode, StringComparison.Ordinal);
        Assert.Empty(Marks(migration.MigrationCode));
        Assert.Equal(["Gloaming:SqliteStrict"], Marks(migration.MetadataCode));
        Assert.Equal(["Gloaming:SqliteStrict"], Marks(migration.SnapshotCode));
    }

    [Fact]
    public void UseSqliteStrictTables_InTwoContexts_LetsThemShareOneModel()
    {
        using var first = SharedModelContext.Create(options => options.UseSqliteStrictTables());
        using var second = SharedModelContext.Create(options => options.UseSqliteStrictTables());

        Assert.Same(first.Model, second.Model);
    }

    [Fact]
    public async Task UseSqliteStrictTables_InAPooledContextFactory_GivesAStrictTable()
    {
        const string database = "Data Source=pooled;Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(database);
        await connection.OpenAsync(Token);
        await using var services = new ServiceCollection()
            .AddPooledDbContextFactory<SharedModelContext>(options =>
                options.UseSqlite(database).UseSqliteStrictTables()
            )
            .BuildServiceProvider();
        var contexts = services.GetRequiredService<IDbContextFactory<SharedModelContext>>();

        // The second context is the first one again, taken from the pool.
        for (int use = 0; use < 2; use++)
        {
            connection.Execute("DROP TABLE IF EXISTS work");
            await using var context = await contexts.CreateDbContextAsync(Token);
            await context.Database.EnsureCreatedAsync(Token);

            Assert.Equal(["work 1"], connection.Read(TestDatabase.StrictTables));
        }
    }

    private static ScaffoldedMigration AddMigration(DbContext context)
    {
        var services = new ServiceCollection()
            .AddEntityFrameworkDesignTimeServices()
            .AddDbContextDesignTimeServices(context);
        var provider = typeof(SqliteDbContextOptionsBuilderExtensions).Assembly;
        string providerServices = provider
            .GetCustomAttribute<DesignTimeProviderServicesAttribute>()!
            .TypeName;
        (
            (IDesignTimeServices)provider.CreateInstance(providerServices)!
        ).ConfigureDesignTimeServices(services);
        using var built = services.BuildServiceProvider();
        using var scope = built.CreateScope();

        return scope
            .ServiceProvider.GetRequiredService<IMigrationsScaffolder>()
            .ScaffoldMigration("Next", "Orders");
    }

    // Every annotation of Gloaming in a generated file.
    private static string[] Marks(string code) =>
        [.. Mark().Matches(code).Select(match => match.Value).Distinct()];

    [GeneratedRegex(@"Gloaming:\w+")]
    private static partial Regex Mark();

    // With EF's shared service provider, as in an application, so that EF keeps the model.
    private sealed class SharedModelContext(DbContextOptions<SharedModelContext> options)
        : DbContext(options)
    {
        internal static SharedModelContext Create(Action<DbContextOptionsBuilder> configureOptions)
        {
            var options = new DbContextOptionsBuilder<SharedModelContext>().UseSqlite(
                "Data Source=:memory:"
            );
            configureOptions(options);
            return new(options.Options);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            MappedTable.Map(modelBuilder);
    }
}
