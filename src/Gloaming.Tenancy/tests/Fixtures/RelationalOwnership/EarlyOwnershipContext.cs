using Microsoft.EntityFrameworkCore;

namespace RelationalOwnershipConsumer;

/// <summary>The same model, with the tenant ownership declared before the complex values.</summary>
public sealed class EarlyOwnershipContext(DbContextOptions options, string tenant)
    : RelationalDocumentsContext(options, tenant)
{
    protected override bool RegisterOwnershipFirst => true;
}
