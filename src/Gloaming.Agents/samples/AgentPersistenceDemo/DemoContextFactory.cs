using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.AgentPersistenceDemo;

// The stores write through contexts of their own. These have the consumer context's options and
// partition, as contexts from a scoped factory in the same dependency-injection scope would.
public sealed class DemoContextFactory(DbContextOptions<DemoContext> options, string partition)
    : IDbContextFactory<DemoContext>
{
    public DemoContext CreateDbContext() => new(options, partition);
}
