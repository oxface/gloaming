using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Samples.Wholesale.Sales.OrderAllowances;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Samples.Wholesale.Sales;

public sealed class SalesDbContext(
    DbContextOptions<SalesDbContext> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    public static StorageTable Workflows { get; } = new("sales", "workflow_instances");

    // The inbox and outbox are not in the EF model: the module's migration creates them from the
    // storage DDL.
    public static StorageTable Inbox { get; } = new("sales", "inbox_messages");
    public static StorageTable Outbox { get; } = new("sales", "outbox_messages");

    internal DbSet<CustomerRow> Customers => Set<CustomerRow>();
    internal DbSet<AddressRow> Addresses => Set<AddressRow>();
    internal DbSet<DraftOrderRow> DraftOrders => Set<DraftOrderRow>();
    internal DbSet<DraftOrderLineRow> DraftOrderLines => Set<DraftOrderLineRow>();
    internal DbSet<DraftOrderGrantRow> DraftOrderGrants => Set<DraftOrderGrantRow>();
    internal DbSet<OrderAllowanceRow> OrderAllowances => Set<OrderAllowanceRow>();
    internal string RequiredOrganizationKey => tenancy.Current.RequireTenant().Value;

    // Fails an operation without an Organization before it opens a connection or does other work.
    internal void RequireOrganization() => tenancy.Current.RequireTenant();

    // Row security needs a transaction around every command, so a read owns one unless its caller
    // already began one. A read has nothing to commit.
    internal async Task<IDbContextTransaction?> BeginReadAsync(
        CancellationToken cancellationToken
    ) =>
        Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken)
            : null;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureEventReactions();
        modelBuilder.HasDefaultSchema("sales");
        DraftOrderMapping.Configure(modelBuilder, () => RequiredOrganizationKey);
        DraftOrderGrantRow.Configure(modelBuilder, () => RequiredOrganizationKey);
        OrderAllowanceRow.Configure(modelBuilder, () => RequiredOrganizationKey);
        SalesCommandReceiptRow.Configure(modelBuilder, () => RequiredOrganizationKey);
        modelBuilder.ConfigureWorkflows("sales", "workflow_instances", "jsonb");
        var audit = modelBuilder.ConfigureAudit("sales", "audit_entries");
        audit.Property(row => row.Details).HasColumnType("jsonb");
        audit.HasTenantOwnership(row => row.TenantKey!, () => RequiredOrganizationKey);
        var customer = modelBuilder.Entity<CustomerRow>();
        customer.ToTable("customer_profiles", table =>
            table.HasCheckConstraint("positive_version", "version >= 1")
        );
        customer.HasKey(row => row.Id);
        customer.HasAlternateKey(row => new { row.OrganizationKey, row.Id });
        customer.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        customer.Property(row => row.Code).HasColumnName("code").HasMaxLength(128);
        customer.Property(row => row.DisplayName).HasColumnName("display_name").HasMaxLength(256);
        customer
            .Property(row => row.Version)
            .HasColumnName("version")
            .IsConcurrencyToken()
            .ValueGeneratedNever();
        customer.HasIndex(row => new { row.OrganizationKey, row.Code }).IsUnique();
        customer.HasTenantOwnership(row => row.OrganizationKey, () => RequiredOrganizationKey);
        customer
            .Property(row => row.OrganizationKey)
            .HasColumnName("organization_key")
            .HasMaxLength(256);

        var address = modelBuilder.Entity<AddressRow>();
        address.ToTable("customer_addresses");
        address.HasKey(row => row.Id);
        address.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        address.Property(row => row.CustomerId).HasColumnName("customer_id");
        address.Property(row => row.AddressLine).HasColumnName("address_line").HasMaxLength(512);
        // This profile demonstration has exactly one address per customer.
        address.HasIndex(row => new { row.OrganizationKey, row.CustomerId }).IsUnique();
        address
            .HasOne<CustomerRow>()
            .WithMany()
            .HasForeignKey(row => new { row.OrganizationKey, row.CustomerId })
            .HasPrincipalKey(row => new { row.OrganizationKey, row.Id })
            .OnDelete(DeleteBehavior.Restrict);
        address.HasTenantOwnership(row => row.OrganizationKey, () => RequiredOrganizationKey);
        address
            .Property(row => row.OrganizationKey)
            .HasColumnName("organization_key")
            .HasMaxLength(256);
    }
}
