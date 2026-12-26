using Microsoft.EntityFrameworkCore;

namespace RelationalOwnershipConsumer;

/// <summary>The same model, with the tenant ownership declared before the complex values.</summary>
public sealed class EarlyValueShapesContext(DbContextOptions options, string tenant)
    : ValueShapesContext(options, tenant)
{
    protected override bool RegisterOwnershipFirst => true;
}
