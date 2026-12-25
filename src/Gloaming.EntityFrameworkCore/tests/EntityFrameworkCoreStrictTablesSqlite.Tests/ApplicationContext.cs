using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.StrictTablesSqlite.Tests;

// An application's context whose model holds what the test configures. With the shared service
// provider EF would keep the model of the first context.
internal sealed class ApplicationContext(
    DbContextOptions<ApplicationContext> options,
    Action<ModelBuilder> configure
) : DbContext(options)
{
    internal static ApplicationContext Create(
        Action<ModelBuilder> configure,
        Action<DbContextOptionsBuilder> configureOptions,
        SqliteConnection? connection = null
    )
    {
        var options = new DbContextOptionsBuilder<ApplicationContext>()
            .UseSqlite(connection ?? new SqliteConnection("Data Source=:memory:"))
            .EnableServiceProviderCaching(false);
        configureOptions(options);
        return new(options.Options, configure);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
}
