using System.Reflection;
using System.Text.RegularExpressions;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests.Consumer;
using Gloaming.Messaging.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// The mapping refuses a context without UseSqliteStrictTables. It learns of the call from a mark on
// the model, which must be there in every context with the call and in no migration.
public sealed partial class StrictTablesCallTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Roles => new(MappedDdl.All.Select(ddl => ddl.Role));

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

        Assert.StartsWith(
            "Call UseSqliteStrictTables() after UseSqlite(...)",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    // EF keeps the model of a context type, so the first context must not vouch for the second.
    [Fact]
    public void MappedTable_InAContextWithoutTheCallAfterOneWithIt_IsRejected()
    {
        using var with = OrdersDbContext.Create("Data Source=:memory:");
        using var without = new OrdersDbContext(
            new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite("Data Source=:memory:").Options
        );

        Assert.NotNull(with.Model);
        Assert.Throws<InvalidOperationException>(() => without.Model);
    }

    // What `dotnet ef migrations add` does before it writes its files.
    [Fact]
    public void MigrationsAdd_WithoutUseSqliteStrictTables_IsRejected()
    {
        using var context = new OrdersDbContext(
            new DbContextOptionsBuilder<OrdersDbContext>().UseSqlite("Data Source=:memory:").Options
        );

        var failure = Assert.Throws<InvalidOperationException>(() => AddMigration(context));

        Assert.Contains("UseSqliteStrictTables()", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MigrationsAdd_InTheContextOfADesignTimeFactory_StoresOnlyTheMarkOfTheTable()
    {
        using var context = new OrdersDesignTimeFactory().CreateDbContext([]);

        var migration = AddMigration(context);

        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Empty(Marks(migration.MigrationCode));
        Assert.Equal(["Gloaming:SqliteStrict"], Marks(migration.MetadataCode));
        Assert.Equal(["Gloaming:SqliteStrict"], Marks(migration.SnapshotCode));
    }

    [Fact]
    public void UseSqliteStrictTables_InTwoContexts_LetsThemShareOneModel()
    {
        using var first = OrdersDbContext.Create("Data Source=:memory:");
        using var second = OrdersDbContext.Create("Data Source=:memory:");

        Assert.Same(first.Model, second.Model);
    }

    [Fact]
    public async Task UseSqliteStrictTables_InAPooledContextFactory_GivesTablesThatPassVerification()
    {
        const string database = "Data Source=pooled;Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(database);
        await connection.OpenAsync(Token);
        await using var services = new ServiceCollection()
            .AddPooledDbContextFactory<OrdersDbContext>(options =>
                options.UseSqlite(database).UseSqliteStrictTables()
            )
            .BuildServiceProvider();
        var contexts = services.GetRequiredService<IDbContextFactory<OrdersDbContext>>();

        // The second context is the first one again, taken from the pool.
        for (int use = 0; use < 2; use++)
        {
            await using var context = await contexts.CreateDbContextAsync(Token);
            await context.Database.MigrateAsync(Token);
        }

        await SqliteMessagingSchema.VerifyOutboxTableAsync(
            connection,
            new StorageTable("main", "outbox"),
            Token
        );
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
}
