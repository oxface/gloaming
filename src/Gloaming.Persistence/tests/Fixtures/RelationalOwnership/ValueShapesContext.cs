using Gloaming.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace RelationalOwnershipConsumer;

public class ValueShapesContext(DbContextOptions options, string tenant) : DbContext(options)
{
    public string RequiredTenant => tenant;
    public DbSet<ValueShapesRow> Rows => Set<ValueShapesRow>();
    protected virtual bool ProtectWrites => true;
    protected virtual bool RegisterOwnershipFirst => false;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var row = modelBuilder.Entity<ValueShapesRow>().ToTable("rows", "value_shapes");
        row.Property(x => x.Id).ValueGeneratedNever();
        if (ProtectWrites && RegisterOwnershipFirst)
            row.HasTenantOwnership(x => x.Tenant, () => RequiredTenant, "Scope");

        row.ComplexProperty(x => x.Position);
        row.ComplexProperty(x => x.OptionalPosition).IsRequired(false);
        row.ComplexProperty(
            x => x.Data,
            data =>
                data.Property(x => x.Code)
                    .HasConversion(value => value.Value, value => new ReferenceCode(value))
        );
        row.ComplexProperty(
            x => x.OptionalData,
            optional =>
            {
                optional.IsRequired(false);
                optional.HasDiscriminator();
            }
        );
        // Npgsql stores primitive collections as native arrays; this consumer keeps one as jsonb
        // there. The other providers already store primitive collections as JSON text.
        if (Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
            row.Property(x => x.JsonArray).HasColumnType("jsonb");

        if (ProtectWrites && !RegisterOwnershipFirst)
            row.HasTenantOwnership(x => x.Tenant, () => RequiredTenant, "Scope");
        else if (!ProtectWrites)
            row.HasQueryFilter("Scope", x => x.Tenant == RequiredTenant);
    }

    // The save coordinator runs the tenant guard on every save. The guard resolves no scoped
    // service, so one provider serves every context; each context installs its own coordinator.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddTenantOwnershipValidation<ValueShapesContext, string>(context => context.RequiredTenant)
        .BuildServiceProvider();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (ProtectWrites)
            optionsBuilder.ConfigureGloamingCapabilities<ValueShapesContext>(Capabilities);
    }
}

public sealed class NativeValueShapesContext(DbContextOptions options, string tenant)
    : ValueShapesContext(options, tenant)
{
    protected override bool ProtectWrites => false;
}

public sealed class EarlyValueShapesContext(DbContextOptions options, string tenant)
    : ValueShapesContext(options, tenant)
{
    protected override bool RegisterOwnershipFirst => true;
}

public sealed class ValueShapesRow
{
    public Guid Id { get; set; }
    public string Tenant { get; set; } = "";
    public Coordinate Position { get; set; } = new(1, 2);
    public Coordinate? OptionalPosition { get; set; }
    public ArrayData Data { get; set; } = new();
    public OptionalValue? OptionalData { get; set; }
    public string[] RootArray { get; set; } = ["Original"];
    public List<string> RootList { get; set; } = ["Original"];
    public string[] JsonArray { get; set; } = ["Original"];
}

public readonly record struct Coordinate(double Latitude, double Longitude);

public readonly record struct ReferenceCode(string Value);

public sealed class ArrayData
{
    public int[] Numbers { get; set; } = [1];
    public List<string> Names { get; set; } = ["Original"];
    public ReferenceCode Code { get; set; } = new("Original");
}

public sealed class OptionalValue
{
    public string? Text { get; set; }
}
