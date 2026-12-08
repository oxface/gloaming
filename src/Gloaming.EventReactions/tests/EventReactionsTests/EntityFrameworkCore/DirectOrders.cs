using Gloaming.EntityFrameworkCore;
using Gloaming.EventReactions.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.Tests;

// A small native EF consumer: tracked roots raise facts and required reactions edit other rows.
public sealed record OrderSubmitted(Guid Id, decimal Amount);

public sealed record AllowanceAllocated(Guid Id, decimal Amount);

public sealed record OrderDeleted(Guid Id, decimal Amount);

public sealed class AllowanceExceededException(decimal ceiling, decimal requested)
    : Exception("The accepted orders would exceed this consumer's allowance.")
{
    public decimal Ceiling { get; } = ceiling;
    public decimal Requested { get; } = requested;
}

public sealed class DirectOrdersModule;

// Consumer-owned inheritance is independent of event collection.
public abstract class OwnedEntity
{
    public string Owner { get; protected set; } = "";
}

public sealed class DirectOrder : OwnedEntity
{
    private DirectOrder() { }

    public PendingEvents Events { get; } = new();

    public Guid Id { get; private set; }
    public decimal Amount { get; private set; }
    public bool Submitted { get; private set; }
    public long Version { get; private set; }

    public static DirectOrder Draft(string owner, Guid id, decimal amount)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        return new()
        {
            Owner = owner,
            Id = id,
            Amount = amount,
            Version = 1,
        };
    }

    public void Submit()
    {
        if (Submitted)
            throw new InvalidOperationException("This order was already submitted.");

        Submitted = true;
        Version = checked(Version + 1);
        Events.Raise(new OrderSubmitted(Id, Amount));
    }

    public void Delete()
    {
        if (!Submitted)
            throw new InvalidOperationException(
                "This example deletes previously submitted orders."
            );

        Events.Raise(new OrderDeleted(Id, Amount));
    }
}

public sealed class DirectAllowance : OwnedEntity
{
    private DirectAllowance() { }

    public PendingEvents Events { get; } = new();

    public decimal Ceiling { get; private set; }
    public decimal Reserved { get; private set; }
    public long Version { get; private set; }

    public static DirectAllowance Open(string owner, decimal ceiling)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ceiling);

        return new()
        {
            Owner = owner,
            Ceiling = ceiling,
            Version = 1,
        };
    }

    public void Reserve(Guid order, decimal amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        decimal next = checked(Reserved + amount);
        if (next > Ceiling)
            throw new AllowanceExceededException(Ceiling, next);

        Reserved = next;
        Version = checked(Version + 1);
        Events.Raise(new AllowanceAllocated(order, amount));
    }

    public void Release(decimal amount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        if (amount > Reserved)
            throw new InvalidOperationException(
                "The allocation cannot exceed the reserved allowance."
            );

        Reserved -= amount;
        Version = checked(Version + 1);
    }
}

public sealed class DirectReceipt
{
    public required string Owner { get; set; }
    public Guid OrderId { get; set; }
}

public sealed class DirectAllocation
{
    public required string Owner { get; set; }
    public Guid OrderId { get; set; }
    public decimal Amount { get; set; }
}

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

public static class DirectOrdersRegistration
{
    public static IServiceCollection AddDirectOrdersModule(
        this IServiceCollection services,
        string connection,
        Action<
            EventReactionRegistration<DirectOrdersContext, DirectOrdersModule>
        >? configureEvents = null
    )
    {
        services.AddEventReactions<DirectOrdersContext, DirectOrdersModule>(events =>
        {
            events.CollectFrom<DirectOrder>(order => order.Events);
            events.CollectFrom<DirectAllowance>(allowance => allowance.Events);
            events.AddReaction<OrderSubmitted, ReserveOrderAllowance>();
            events.AddReaction<OrderSubmitted, RecordOrderReceipt>();
            events.AddReaction<AllowanceAllocated, RecordOrderAllocation>();
            events.AddReaction<OrderDeleted, ReleaseOrderAllowance>();
            configureEvents?.Invoke(events);
        });
        return services.AddDbContext<DirectOrdersContext>(
            (provider, options) =>
                options
                    .ConfigureGloamingCapabilities<DirectOrdersContext>(provider)
                    .UseNpgsql(connection)
        );
    }
}

internal sealed class ReserveOrderAllowance(DirectOrdersContext database)
    : IEventReaction<OrderSubmitted>,
        ISynchronousEventReaction<OrderSubmitted>
{
    public void Handle(OrderSubmitted fact) =>
        database.Allowances.Single().Reserve(fact.Id, fact.Amount);

    public async Task HandleAsync(OrderSubmitted fact, CancellationToken cancellationToken) =>
        (await database.Allowances.SingleAsync(cancellationToken)).Reserve(fact.Id, fact.Amount);
}

internal sealed class RecordOrderReceipt(DirectOrdersContext database)
    : IEventReaction<OrderSubmitted>,
        ISynchronousEventReaction<OrderSubmitted>
{
    public void Handle(OrderSubmitted fact) =>
        database.Receipts.Add(new() { Owner = database.Owner, OrderId = fact.Id });

    public Task HandleAsync(OrderSubmitted fact, CancellationToken cancellationToken)
    {
        Handle(fact);
        return Task.CompletedTask;
    }
}

internal sealed class RecordOrderAllocation(DirectOrdersContext database)
    : IEventReaction<AllowanceAllocated>,
        ISynchronousEventReaction<AllowanceAllocated>
{
    public void Handle(AllowanceAllocated fact) =>
        database.Allocations.Add(
            new()
            {
                Owner = database.Owner,
                OrderId = fact.Id,
                Amount = fact.Amount,
            }
        );

    public Task HandleAsync(AllowanceAllocated fact, CancellationToken cancellationToken)
    {
        Handle(fact);
        return Task.CompletedTask;
    }
}

internal sealed class ReleaseOrderAllowance(DirectOrdersContext database)
    : IEventReaction<OrderDeleted>,
        ISynchronousEventReaction<OrderDeleted>
{
    public void Handle(OrderDeleted fact)
    {
        var allocation = database.Allocations.Single(row => row.OrderId == fact.Id);
        CheckAmount(fact, allocation);
        database.Allowances.Single().Release(fact.Amount);
        database.Allocations.Remove(allocation);
        database.Receipts.Remove(database.Receipts.Single(row => row.OrderId == fact.Id));
    }

    public async Task HandleAsync(OrderDeleted fact, CancellationToken cancellationToken)
    {
        var allocation = await database.Allocations.SingleAsync(
            row => row.OrderId == fact.Id,
            cancellationToken
        );
        CheckAmount(fact, allocation);
        (await database.Allowances.SingleAsync(cancellationToken)).Release(fact.Amount);
        database.Allocations.Remove(allocation);
        database.Receipts.Remove(
            await database.Receipts.SingleAsync(row => row.OrderId == fact.Id, cancellationToken)
        );
    }

    private static void CheckAmount(OrderDeleted fact, DirectAllocation allocation)
    {
        if (allocation.Amount != fact.Amount)
            throw new InvalidOperationException("Deletion differs from the accepted allocation.");
    }
}
