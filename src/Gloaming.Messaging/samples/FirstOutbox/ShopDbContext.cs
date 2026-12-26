using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Messaging.FirstOutbox;

public sealed class ShopDbContext(string connectionString) : DbContext
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.UseSqlite(connectionString);
}
