using System.Data.Common;
using Gloaming.Messaging;
using Microsoft.EntityFrameworkCore;
using Seam.Contracts;

namespace Seam.Behaviour;

/// <summary>Marker key for a store used without EF (the Dapper path).</summary>
public sealed class DapperModule;

public sealed class Order
{
    public Guid Id { get; set; }
    public string Note { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>An ordinary consumer context; its type doubles as the store key.</summary>
public sealed class ShopContext(DbContextOptions<ShopContext> options, string? schema) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        if (schema is not null)
            modelBuilder.HasDefaultSchema(schema);
        modelBuilder.Entity<Order>().ToTable("orders").Property(o => o.Note).HasColumnName("note");
        modelBuilder.Entity<Order>().Property(o => o.Id).HasColumnName("id");
        modelBuilder.Entity<Order>().Property(o => o.At).HasColumnName("at");
    }
}

/// <summary>
/// What one database contributes to the shared suite: connections, DDL and the database package's
/// stores. Test code only; nothing here ships.
/// </summary>
public abstract class StorageHarness
{
    public abstract string Name { get; }
    public abstract bool SingleWriter { get; }

    /// <summary>Opens a new connection; extra settings use the driver's connection-string syntax.</summary>
    public abstract Task<DbConnection> OpenAsync(int? commandTimeoutSeconds = null);

    /// <summary>The transaction a caller would typically open (PostgreSQL ReadCommitted; SQLite deferred).</summary>
    public abstract Task<DbTransaction> BeginCallerTransactionAsync(DbConnection connection);

    /// <summary>Drops and recreates the outbox, inbox, receipt and orders tables.</summary>
    public abstract Task ResetAsync();

    public abstract string OrdersTable { get; }
    public abstract string OutboxTable { get; }
    public abstract string InboxTable { get; }

    public abstract IOutbox<TStore> Outbox<TStore>();
    public abstract IOutboxDispatcher<TStore> Dispatcher<TStore>(
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? policy = null
    );
    public abstract IInbox<TStore> Inbox<TStore>();
    public abstract IInboxProcessor<TStore> Processor<TStore>(TimeSpan retryDelay);
    public abstract Task<ReceiptAttempt> AcquireAsync(DbTransaction transaction, ReceiptKey key, string input);
    public abstract Task RetainAsync(DbTransaction transaction, ReceiptKey key, string input, string result);

    public abstract ShopContext Context(DbConnection connection);
    public abstract bool IsUniqueViolation(DbException exception);
    public abstract string DescribeError(DbException exception);
}
