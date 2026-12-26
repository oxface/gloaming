using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.SqlServer.IntegrationTests;

// A consumer whose audit table keeps milliseconds and two decimals.
internal sealed class RoundingAuditDatabase(
    DbContextOptions<RoundingAuditDatabase> options,
    TestDatabase provider
) : DbContext(options)
{
    internal const string Cost = "Cost";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.ConfigureAudit("operations", "rounded_log");
        provider.MapJson(audit.Property(row => row.Details));
        audit.Property(row => row.OccurredAt).HasColumnType("datetimeoffset(3)");
        audit.Property<decimal>(Cost).HasColumnName("cost").HasColumnType("numeric(9,2)");
        modelBuilder.Entity<BusinessRow>().ToTable("documents", "operations");
    }
}
