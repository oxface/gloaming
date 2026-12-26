using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JsonOwnershipConsumer;

/// <summary>
/// One tenant-owned entity with three JSON columns: an object with a nested collection, an object
/// with an optional nested value and two nested collections, and a root collection.
/// </summary>
/// <remarks>
/// EF Core can't bind a complex collection or a complex value to a constructor, so the records that
/// contain one have a private parameterless constructor. The tests create the table with
/// <c>EnsureCreated</c> in a database that they throw away; an application uses migrations.
/// </remarks>
public class JsonDocumentsContext(DbContextOptions options, string tenant) : DbContext(options)
{
    public string RequiredTenant => tenant;
    public DbSet<JsonDocumentRow> Documents => Set<JsonDocumentRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var row = modelBuilder.Entity<JsonDocumentRow>();
        row.ToTable("documents", "json_consumer");
        row.HasKey(x => x.Id);
        row.Property(x => x.Id).ValueGeneratedNever();
        row.Property(x => x.Tenant).HasColumnName("tenant_key");
        row.HasQueryFilter("Archived", x => !x.Archived);
        row.ComplexProperty(
            x => x.Content,
            content =>
            {
                content.ToJson("ContentJson");
                content.ComplexCollection(x => x.Levels);
            }
        );
        row.ComplexProperty(
            x => x.Draft,
            draft =>
            {
                draft.ToJson("DraftJson");
                draft.ComplexProperty(x => x.SelectedType).IsRequired(false);
                draft.ComplexCollection(x => x.References);
                draft.ComplexCollection(
                    x => x.Requirements,
                    requirements => requirements.Property(x => x.Priority).HasConversion<string>()
                );
            }
        );
        row.ComplexCollection(x => x.Defaults).ToJson("DefaultsJson");
        row.HasTenantOwnership(x => x.Tenant, () => RequiredTenant, "TenantScope");
    }

    // The save coordinator runs the tenant guard on every save. The guard resolves no scoped
    // service, so one provider serves every context; each context installs its own coordinator.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddTenantOwnershipSaveGuard<JsonDocumentsContext>()
        .BuildServiceProvider();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseGloamingSaveCoordinator<JsonDocumentsContext>(Capabilities);
    }
}
