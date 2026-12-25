using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// A consumer's context whose model holds only what the test configures, under the conventions, if
// any, that the consumer gives every property of a type. With the shared service provider EF would
// keep the model of the first context.
internal sealed class MappingContext(
    DbContextOptions<MappingContext> options,
    Action<ModelBuilder> configure,
    Action<ModelConfigurationBuilder>? conventions
) : DbContext(options)
{
    internal static MappingContext Create(
        Action<ModelBuilder> configure,
        SqliteConnection? connection = null,
        Action<ModelConfigurationBuilder>? conventions = null
    ) =>
        new(
            Options(connection ?? new SqliteConnection("Data Source=:memory:"))
                .UseSqliteStrictTables()
                .Options,
            configure,
            conventions
        );

    internal static MappingContext Create(
        Action<ModelBuilder> configure,
        Action<DbContextOptionsBuilder> configureOptions
    )
    {
        var options = Options(new SqliteConnection("Data Source=:memory:"));
        configureOptions(options);
        return new(options.Options, configure, null);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        conventions?.Invoke(configurationBuilder);

    protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);

    private static DbContextOptionsBuilder<MappingContext> Options(SqliteConnection connection) =>
        new DbContextOptionsBuilder<MappingContext>()
            .UseSqlite(connection)
            .EnableServiceProviderCaching(false);
}
