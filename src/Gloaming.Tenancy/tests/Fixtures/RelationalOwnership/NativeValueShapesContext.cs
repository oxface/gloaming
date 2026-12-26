using Microsoft.EntityFrameworkCore;

namespace RelationalOwnershipConsumer;

public sealed class NativeValueShapesContext(DbContextOptions options, string tenant)
    : ValueShapesContext(options, tenant)
{
    protected override bool ProtectWrites => false;
}
