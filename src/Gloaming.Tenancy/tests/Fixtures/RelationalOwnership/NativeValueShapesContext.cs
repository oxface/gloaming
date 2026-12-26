using Microsoft.EntityFrameworkCore;

namespace RelationalOwnershipConsumer;

/// <summary>
/// The same model with a plain query filter instead of tenant ownership. The tests compare the
/// tables of both, so that ownership is shown to change no column.
/// </summary>
public sealed class NativeValueShapesContext(DbContextOptions options, string tenant)
    : ValueShapesContext(options, tenant)
{
    protected override bool ProtectWrites => false;
}
