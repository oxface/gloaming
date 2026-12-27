using Gloaming.EventReactions.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.Sqlite.Tests;

// A small native EF consumer: tracked roots raise the dependency-free ReactionEvents and required
// reactions edit other rows.
public sealed class DirectOrdersContext(DbContextOptions<DirectOrdersContext> options)
    : DbContext(options)
{
    public string Owner { get; } = "alpha";
    public DbSet<DirectOrder> Orders => Set<DirectOrder>();
    public DbSet<DirectAllowance> Allowances => Set<DirectAllowance>();
    public DbSet<DirectReceipt> Receipts => Set<DirectReceipt>();
    public DbSet<DirectAllocation> Allocations => Set<DirectAllocation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureEventReactions();
        modelBuilder.HasDefaultSchema("direct_orders");
        var order = modelBuilder.Entity<DirectOrder>();
        order.HasBaseType((Type?)null);
        order.ToTable("orders");
        order.Ignore(row => row.Events);
        order.HasKey(row => new { row.Owner, row.Id });
        order.Property(row => row.Id).ValueGeneratedNever();
        order.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
        order.HasQueryFilter(row => row.Owner == Owner);
        var allowance = modelBuilder.Entity<DirectAllowance>();
        allowance.HasBaseType((Type?)null);
        allowance.ToTable("allowances");
        allowance.Ignore(row => row.Events);
        allowance.HasKey(row => row.Owner);
        allowance.Property(row => row.Version).IsConcurrencyToken().ValueGeneratedNever();
        allowance.HasQueryFilter(row => row.Owner == Owner);
        var receipt = modelBuilder.Entity<DirectReceipt>();
        receipt.ToTable("receipts");
        receipt.HasKey(row => new { row.Owner, row.OrderId });
        receipt.HasQueryFilter(row => row.Owner == Owner);
        receipt
            .HasOne<DirectOrder>()
            .WithMany()
            .HasForeignKey(row => new { row.Owner, row.OrderId })
            .OnDelete(DeleteBehavior.Restrict);
        var allocation = modelBuilder.Entity<DirectAllocation>();
        allocation.ToTable("allocations");
        allocation.HasKey(row => new { row.Owner, row.OrderId });
        allocation.HasQueryFilter(row => row.Owner == Owner);
        allocation
            .HasOne<DirectOrder>()
            .WithMany()
            .HasForeignKey(row => new { row.Owner, row.OrderId })
            .OnDelete(DeleteBehavior.Restrict);
    }
}
