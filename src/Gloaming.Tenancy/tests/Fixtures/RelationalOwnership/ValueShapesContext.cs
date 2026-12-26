using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore;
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
        .AddTenantOwnershipSaveGuard<ValueShapesContext>()
        .BuildServiceProvider();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (ProtectWrites)
            optionsBuilder.UseGloamingSaveCoordinator<ValueShapesContext>(Capabilities);
    }
}
