using Microsoft.EntityFrameworkCore;

namespace RelationalOwnershipConsumer;

public sealed class EarlyOwnershipContext(DbContextOptions options, string tenant)
    : RelationalDocumentsContext(options, tenant)
{
    protected override bool RegisterOwnershipFirst => true;
}
