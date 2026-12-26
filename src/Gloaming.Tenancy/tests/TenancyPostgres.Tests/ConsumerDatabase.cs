using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

// Executable independent consumer: no Wholesale, Access, web or transport dependency.
internal sealed class ConsumerDatabase(
    DbContextOptions<ConsumerDatabase> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    internal string RequiredPartition => tenancy.Current.RequireTenant().Value;
    internal DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var notes = modelBuilder.Entity<Note>();
        notes.ToTable("Owned Notes", "workspace");
        notes.HasKey(row => row.Id);
        notes.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        notes.Property(row => row.Partition).HasColumnName("Partition\"Key");
        notes.Property(row => row.Body).HasColumnName("body");
        notes.Property(row => row.Revision).HasColumnName("revision").HasDefaultValue(10);
        notes.ComplexProperty(
            row => row.Review,
            review =>
            {
                review
                    .Property(value => value.Summary)
                    .HasColumnName("review_summary")
                    .HasDefaultValue("Unreviewed");
                review.ComplexProperty(
                    value => value.Notes,
                    notes =>
                        notes
                            .Property(value => value.Text)
                            .HasColumnName("review_note")
                            .HasDefaultValue("Original note")
                );
            }
        );
        notes.ComplexProperty(
            row => row.Detail,
            detail =>
            {
                detail.ToJson("detail");
                detail.IsRequired(false);
                detail.ComplexCollection(value => value.Parts);
            }
        );
        notes
            .HasTenantOwnership(row => row.Partition, () => RequiredPartition, "PartitionScope")
            .HasRls();
        modelBuilder.HasRlsSetting(ProofDatabase.Setting);
    }
}
