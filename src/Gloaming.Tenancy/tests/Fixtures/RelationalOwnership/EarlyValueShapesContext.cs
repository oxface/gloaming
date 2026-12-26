using Microsoft.EntityFrameworkCore;

namespace RelationalOwnershipConsumer;

public sealed class EarlyValueShapesContext(DbContextOptions options, string tenant)
    : ValueShapesContext(options, tenant)
{
    protected override bool RegisterOwnershipFirst => true;
}
