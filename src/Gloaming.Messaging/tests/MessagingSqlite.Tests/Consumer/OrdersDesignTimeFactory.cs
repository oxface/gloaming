using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Messaging.Sqlite.Tests.Consumer;

// `dotnet ef` builds the context here.
internal sealed class OrdersDesignTimeFactory : IDesignTimeDbContextFactory<OrdersDbContext>
{
    public OrdersDbContext CreateDbContext(string[] args) =>
        OrdersDbContext.Create("Data Source=:memory:");
}
