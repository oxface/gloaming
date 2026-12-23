using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory;

public sealed class InventoryDbContext(
    DbContextOptions<InventoryDbContext> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    // The inbox and outbox are not in the EF model: the module's migration creates them from the
    // storage DDL.
    public static StorageTable Inbox { get; } = new("inventory", "inbox_messages");
    public static StorageTable Outbox { get; } = new("inventory", "outbox_messages");

    internal DbSet<EventStream> EventStreams => Set<EventStream>();
    internal DbSet<StoredEvent> Events => Set<StoredEvent>();
    internal DbSet<StockRow> Stock => Set<StockRow>();
    internal DbSet<StockPositionStateRow> StockPositions => Set<StockPositionStateRow>();
    internal string RequiredOrganizationKey => tenancy.Current.RequireTenant().Value;

    // Fails an operation without an Organization before it opens a connection or does other work.
    internal void RequireOrganization() => tenancy.Current.RequireTenant();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("inventory");
        Reservations.StockReservationMapping.Configure(
            modelBuilder.Entity<Reservations.StockReservation>(),
            () => RequiredOrganizationKey
        );
        var audit = modelBuilder.ConfigureAudit("inventory", "audit_entries");
        audit.Property(row => row.Details).HasColumnType("jsonb");
        audit.HasTenantOwnership(row => row.TenantKey!, () => RequiredOrganizationKey);
        HistoryMapping.Configure(modelBuilder, () => RequiredOrganizationKey);
        InlineStateMapping.Configure(modelBuilder, () => RequiredOrganizationKey);
        var stock = modelBuilder.Entity<StockRow>();
        stock.ToTable("stock_availability");
        stock.HasKey(row => row.Id);
        stock.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        stock.Property(row => row.Sku).HasColumnName("sku").HasMaxLength(128);
        stock.Property(row => row.AvailableQuantity).HasColumnName("available_quantity");
        stock.HasIndex(row => new { row.OrganizationKey, row.Sku }).IsUnique();
        stock.HasTenantOwnership(row => row.OrganizationKey, () => RequiredOrganizationKey);
        stock
            .Property(row => row.OrganizationKey)
            .HasColumnName("organization_key")
            .HasMaxLength(256);
    }
}
