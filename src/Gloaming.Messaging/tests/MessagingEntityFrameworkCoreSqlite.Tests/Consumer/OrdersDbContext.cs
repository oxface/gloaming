using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests.Consumer;

// An application that maps its outbox as the package README shows. `dotnet ef migrations add` wrote
// its migration.
internal sealed class OrdersDbContext(DbContextOptions<OrdersDbContext> options)
    : DbContext(options)
{
    internal static OrdersDbContext Create(string connectionString) =>
        new(
            new DbContextOptionsBuilder<OrdersDbContext>()
                .UseSqlite(connectionString)
                .UseSqliteStrictTables()
                .Options
        );

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ConfigureSqliteOutboxTable(new StorageTable("main", "outbox"));
}

// `dotnet ef` builds the context here.
internal sealed class OrdersDesignTimeFactory : IDesignTimeDbContextFactory<OrdersDbContext>
{
    public OrdersDbContext CreateDbContext(string[] args) =>
        OrdersDbContext.Create("Data Source=:memory:");
}
