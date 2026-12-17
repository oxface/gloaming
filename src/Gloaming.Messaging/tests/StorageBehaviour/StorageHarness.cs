using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// One storage path's harness: a fresh database with the outbox, inbox and invoices tables, the
// stores bound to it, and the caller's connections and transactions. A database package supplies
// one harness per way a consumer reaches it (plain driver, EF context).
public abstract class StorageHarness<TStore> : IAsyncDisposable
{
    // The quoted names the suite reads stored state from.
    public abstract string OutboxTable { get; }
    public abstract string InboxTable { get; }
    public abstract string InvoiceTable { get; }

    // The invoices table has one key column, id, of the database's Guid type.
    public abstract Task<StorageTransaction> BeginAsync();

    // An open connection with no transaction, as the dispatcher's caller supplies it.
    public abstract Task<DbConnection> DispatchConnectionAsync();

    // Move the selected lease into the past using the provider clock, without sleeping.
    public abstract Task ExpireOutboxLeaseAsync(Guid messageId);

    // An open connection for the suite's own reads.
    public abstract DbConnection Reads { get; }

    public abstract IOutbox<TStore> Outbox { get; }
    public abstract IInbox<TStore> Inbox { get; }
    public abstract IOutboxDeadLetters<TStore> OutboxDeadLetters { get; }
    public abstract IInboxDeadLetters<TStore> InboxDeadLetters { get; }

    public abstract IOutboxDispatcher<TStore> Dispatcher(
        IMessagePublisher publisher,
        IOutboxFailurePolicy<TStore>? failurePolicy = null
    );

    public abstract IInboxProcessor<TStore> Processor(
        Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null
    );

    public abstract Task<long> PendingAsync(DbTransaction transaction, string routeKey);

    public abstract Task<int> DeleteCompletedAsync(
        DbTransaction transaction,
        string routeKey,
        DateTimeOffset completedBefore
    );

    public abstract Task<int> DeleteProcessedAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore
    );

    // The database's current time, which retention cutoffs must not pass.
    public abstract Task<DateTimeOffset> DatabaseNowAsync();

    // Whether transactions write concurrently: dispatchers claim in parallel and a processing step
    // skips a delivery another step holds. A single-writer database serializes them instead.
    public virtual bool ConcurrentWriters => true;

    public abstract ValueTask DisposeAsync();
}

// The caller's transaction, ended the way the caller's data access ends it.
public abstract class StorageTransaction : IAsyncDisposable
{
    public abstract DbTransaction Transaction { get; }

    public abstract Task CommitAsync();

    public abstract Task RollbackAsync();

    public abstract ValueTask DisposeAsync();
}
