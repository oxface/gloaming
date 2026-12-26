using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace RelationalOwnershipConsumer;

/// <summary>
/// One tenant-owned entity with required, nested and optional complex values in the columns of its
/// table, beside a JSON value and a root JSON collection.
/// </summary>
/// <remarks>
/// The tenant is a property of the entity itself. The complex values have no identity and no table
/// of their own. An optional value has a required member, which tells an absent value from one whose
/// other members are null. The tests create the table with <c>EnsureCreated</c> in a database that
/// they throw away; an application uses migrations. The provider tests of this context and of
/// <see cref="ValueShapesContext"/> turn automatic change detection off, and call
/// <c>DetectChanges</c> themselves before a save.
/// </remarks>
public class RelationalDocumentsContext(DbContextOptions options, string tenant)
    : DbContext(options)
{
    public string RequiredTenant => tenant;
    public DbSet<RelationalDocumentRow> Documents => Set<RelationalDocumentRow>();
    protected virtual bool RegisterOwnershipFirst => false;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var row = modelBuilder
            .Entity<RelationalDocumentRow>()
            .ToTable("documents", "inline_consumer");
        row.HasKey(x => x.Id);
        row.Property(x => x.Id).ValueGeneratedNever();
        row.Property(x => x.Tenant).HasColumnName("tenant_key");
        row.HasQueryFilter("Archived", x => !x.Archived);
        if (RegisterOwnershipFirst)
            row.HasTenantOwnership(x => x.Tenant, () => RequiredTenant, "TenantScope");

        row.ComplexProperty(
            x => x.Text,
            text =>
            {
                text.IsRequired();
                text.Property(x => x.Name).HasColumnName("Name").HasMaxLength(200).IsRequired();
                text.Property(x => x.TechnologyContext)
                    .HasColumnName("TechnologyContext")
                    .IsRequired(false);
            }
        );
        row.ComplexProperty(
            x => x.Review,
            review =>
            {
                review.IsRequired();
                review.Property(x => x.Status).HasColumnName("ReviewStatus").IsRequired();
                review.ComplexProperty(
                    x => x.Notes,
                    notes =>
                    {
                        notes.IsRequired();
                        notes.Property(x => x.Summary).HasColumnName("ReviewSummary").IsRequired();
                        notes
                            .Property(x => x.Comment)
                            .HasColumnName("ReviewComment")
                            .IsRequired(false);
                    }
                );
                review.ComplexProperty(
                    x => x.SelectedType,
                    selection =>
                    {
                        selection.IsRequired(false);
                        selection.Property(x => x.Slug).HasColumnName("ReviewSlug").IsRequired();
                        selection.Property(x => x.Revision).HasColumnName("ReviewRevision");
                    }
                );
            }
        );
        row.ComplexProperty(
            x => x.Selection,
            selection =>
            {
                selection.IsRequired(false);
                selection.Property(x => x.Slug).HasColumnName("SelectionSlug").IsRequired();
                selection.Property(x => x.Revision).HasColumnName("SelectionRevision");
            }
        );
        row.ComplexProperty(x => x.Snapshot, snapshot => snapshot.ToJson("SnapshotJson"));
        row.ComplexCollection(x => x.Defaults).ToJson("DefaultsJson");
        if (!RegisterOwnershipFirst)
            row.HasTenantOwnership(x => x.Tenant, () => RequiredTenant, "TenantScope");
    }

    // The save coordinator runs the tenant guard on every save. The guard resolves no scoped
    // service, so one provider serves every context; each context installs its own coordinator.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddTenantOwnershipSaveGuard<RelationalDocumentsContext>()
        .BuildServiceProvider();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseGloamingSaveCoordinator<RelationalDocumentsContext>(Capabilities);
    }
}
