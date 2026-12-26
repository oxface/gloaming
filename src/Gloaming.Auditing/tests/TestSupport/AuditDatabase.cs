using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.TestSupport;

// An ordinary tenantless EF consumer with its own business table and custom audit mapping. It
// installs the save coordinator with the audit registration; no module layout, Ownership,
// Events, Messaging, host or runtime initializer is needed. The JSON mapping is the consumer's
// per database: jsonb on PostgreSQL, text through a value converter on SQL Server and SQLite.
public sealed class AuditDatabase(DbContextOptions<AuditDatabase> options, TestDatabase provider)
    : DbContext(options)
{
    public static AuditDatabase Open(TestDatabase provider, string connection) =>
        new(AuditConsumer.Coordinated<AuditDatabase>(provider, connection), provider);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.ConfigureAudit("operations", "accepted_log");
        provider.MapJson(audit.Property(row => row.Details));
        audit.Property(row => row.Id).HasColumnName("audit_id");
        var business = modelBuilder.Entity<BusinessRow>();
        business.ToTable("documents", "operations", table =>
            table.HasCheckConstraint("nonempty_name", $"{provider.Quote("Name")} <> ''")
        );
        business.HasKey(row => row.Id);
        business.Property(row => row.Id).ValueGeneratedNever();
    }
}
