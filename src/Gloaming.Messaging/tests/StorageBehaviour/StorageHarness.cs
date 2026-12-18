using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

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

    // The same tables' stores configured with another payload budget.
    public abstract IOutbox<TStore> BudgetedOutbox(int maximumPayloadBytes);
    public abstract IInbox<TStore> BudgetedInbox(int maximumPayloadBytes);

    // The same tables' store registrations with another payload budget, and the stores they
    // resolve.
    public abstract void RegisterOutbox(IServiceCollection services, int maximumPayloadBytes);
    public abstract void RegisterInbox(IServiceCollection services, int maximumPayloadBytes);

    public IOutbox<TStore> RegisteredOutbox(int maximumPayloadBytes) =>
        Registered<IOutbox<TStore>>(services => RegisterOutbox(services, maximumPayloadBytes));

    public IInbox<TStore> RegisteredInbox(int maximumPayloadBytes) =>
        Registered<IInbox<TStore>>(services => RegisterInbox(services, maximumPayloadBytes));

    private static TService Registered<TService>(Action<IServiceCollection> register)
        where TService : notnull
    {
        var services = new ServiceCollection();
        register(services);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<TService>();
    }

    public abstract IOutboxDeadLetters<TStore> OutboxDeadLetters { get; }
    public abstract IInboxDeadLetters<TStore> InboxDeadLetters { get; }

    public abstract IOutboxDispatcher<TStore> Dispatcher(
        IMessagePublisher publisher,
        IOutboxFailurePolicy<TStore>? failurePolicy = null
    );

    public abstract IInboxProcessor<TStore> Processor(
        Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null
    );

    // The consumer's business code: an invoice written with its message on the caller's
    // transaction, and the handler that writes an invoice, keyed by the message ID, on the
    // delivery's transaction. These defaults use plain ADO.NET; a harness that runs a sample's
    // own code (Dapper) overrides both.
    public virtual async Task IssueInvoiceAsync(DbTransaction transaction, OutgoingMessage message)
    {
        await InsertInvoiceAsync(transaction, message.MessageId);
        await Outbox.EnqueueAsync(transaction, message, TestContext.Current.CancellationToken);
    }

    public virtual IInboxHandler<TStore> InvoiceHandler() => new InvoiceRowHandler(this);

    private async Task InsertInvoiceAsync(DbTransaction transaction, Guid id)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO " + InvoiceTable + " (id) VALUES (@id)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "id";
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private sealed class InvoiceRowHandler(StorageHarness<TStore> harness) : IInboxHandler<TStore>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            harness.InsertInvoiceAsync(delivery.Transaction, delivery.Message.MessageId);
    }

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
