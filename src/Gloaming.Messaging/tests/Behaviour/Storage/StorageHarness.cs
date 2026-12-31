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

    // An open connection for the suite's own reads.
    public abstract DbConnection Reads { get; }

    public abstract IOutbox<TStore> Outbox { get; }
    public abstract IInbox<TStore> Inbox { get; }

    // The same tables' stores configured with another payload budget.
    public abstract IOutbox<TStore> BudgetedOutbox(int maxPayloadBytes);
    public abstract IInbox<TStore> BudgetedInbox(int maxPayloadBytes);

    // The same tables' store registrations with another payload budget, and the stores they
    // resolve.
    public abstract void RegisterOutbox(IServiceCollection services, int maxPayloadBytes);
    public abstract void RegisterInbox(IServiceCollection services, int maxPayloadBytes);

    // The outbox table's dispatcher registration for the IMessagePublisher the services hold.
    protected abstract void RegisterDispatcher(
        IServiceCollection services,
        OutboxDispatchOptions options
    );

    public IOutbox<TStore> RegisteredOutbox(int maxPayloadBytes) =>
        Registered<IOutbox<TStore>>(services => RegisterOutbox(services, maxPayloadBytes));

    public IInbox<TStore> RegisteredInbox(int maxPayloadBytes) =>
        Registered<IInbox<TStore>>(services => RegisterInbox(services, maxPayloadBytes));

    // The service that a registration adds, resolved in a scope of its own.
    internal static TService Registered<TService>(Action<IServiceCollection> register)
        where TService : notnull
    {
        var services = new ServiceCollection();
        register(services);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<TService>();
    }

    // The same tables' dead-letter store registrations, and the stores they resolve.
    protected abstract void RegisterDeadLetters(IServiceCollection services);

    // The dead-letter store registrations of any outbox and inbox tables.
    protected abstract void RegisterDeadLetters(
        IServiceCollection services,
        StorageTable outbox,
        StorageTable inbox
    );

    public IOutboxDeadLetters<TStore> OutboxDeadLetters =>
        Registered<IOutboxDeadLetters<TStore>>(RegisterDeadLetters);

    public IInboxDeadLetters<TStore> InboxDeadLetters =>
        Registered<IInboxDeadLetters<TStore>>(RegisterDeadLetters);

    // Creates two more pairs of outbox and inbox tables that hold the rows of these, and returns
    // the dead-letter stores of each pair. The first pair differs from these tables in its schema
    // alone, the second in its names alone.
    public abstract Task<
        IReadOnlyList<(IOutboxDeadLetters<TStore> Outbox, IInboxDeadLetters<TStore> Inbox)>
    > CopyTablesAsync();

    protected (IOutboxDeadLetters<TStore> Outbox, IInboxDeadLetters<TStore> Inbox) DeadLettersOf(
        StorageTable outbox,
        StorageTable inbox
    ) =>
        (
            Registered<IOutboxDeadLetters<TStore>>(services =>
                RegisterDeadLetters(services, outbox, inbox)
            ),
            Registered<IInboxDeadLetters<TStore>>(services =>
                RegisterDeadLetters(services, outbox, inbox)
            )
        );

    // Creates one table and fills it with another's rows. Only the package's DDL and the
    // harness's quoted table names are concatenated.
    protected async Task CopyRowsAsync(string createSql, string copy, string original)
    {
        await ExecuteAsync(createSql);
        await ExecuteAsync($"INSERT INTO {copy} SELECT * FROM {original}");
    }

    // The dispatcher the registration resolves, with the failure policy and clock it finds there. By
    // default a claim leases for 30 seconds, a failure retries at once, every route is selected and
    // the system clock times the publication deadline.
    public IOutboxDispatcher<TStore> Dispatcher(
        IMessagePublisher publisher,
        IOutboxFailurePolicy<TStore>? failurePolicy = null,
        OutboxDispatchOptions? options = null,
        TimeProvider? timeProvider = null
    ) =>
        Registered<IOutboxDispatcher<TStore>>(services =>
        {
            services.AddSingleton(publisher);
            if (failurePolicy is not null)
                services.AddSingleton(failurePolicy);
            if (timeProvider is not null)
                services.AddSingleton(timeProvider);

            RegisterDispatcher(
                services,
                options
                    ?? new()
                    {
                        LeaseDuration = TimeSpan.FromSeconds(30),
                        RetryDelay = TimeSpan.Zero,
                    }
            );
        });

    // By default a failure retries at once.
    public abstract IInboxProcessor<TStore> Processor(
        IInboxFailurePolicy<TStore>? failurePolicy = null,
        TimeSpan retryDelay = default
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
        Bind(command, "id", id);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private sealed class InvoiceRowHandler(StorageHarness<TStore> harness) : IInboxHandler<TStore>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            harness.InsertInvoiceAsync(delivery.Transaction, delivery.Message.MessageId);
    }

    // The same tables' backlog and retention registrations. The operations below resolve the role that
    // each registers, which calls the package's static method.
    protected abstract void RegisterBacklogAndRetention(IServiceCollection services);

    public Task<OutboxBacklogSnapshot> BacklogAsync(
        DbTransaction transaction,
        string routeKey,
        CancellationToken? token = null
    ) =>
        Registered<IOutboxBacklog<TStore>>(RegisterBacklogAndRetention)
            .ReadBacklogAsync(
                transaction,
                routeKey,
                token ?? TestContext.Current.CancellationToken
            );

    public async Task<long> PendingAsync(DbTransaction transaction, string routeKey) =>
        (await BacklogAsync(transaction, routeKey)).Pending;

    public Task<InboxBacklogSnapshot> InboxBacklogAsync(
        DbTransaction transaction,
        CancellationToken? token = null
    ) =>
        Registered<IInboxBacklog<TStore>>(RegisterBacklogAndRetention)
            .ReadBacklogAsync(transaction, token ?? TestContext.Current.CancellationToken);

    public Task<int> DeleteCompletedAsync(
        DbTransaction transaction,
        string routeKey,
        DateTimeOffset completedBefore,
        int batchSize = 10,
        CancellationToken? token = null
    ) =>
        Registered<IOutboxRetention<TStore>>(RegisterBacklogAndRetention)
            .DeleteDispatchedBatchAsync(
                transaction,
                routeKey,
                completedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

    public Task<int> DeleteProcessedAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DateTimeOffset processedBefore,
        CancellationToken? token = null,
        int batchSize = 10
    ) =>
        Registered<IInboxRetention<TStore>>(RegisterBacklogAndRetention)
            .DeleteProcessedBatchAsync(
                transaction,
                subscriptionKey,
                producerKey,
                processedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

    // The database's current time.
    public abstract Task<DateTimeOffset> DatabaseNowAsync();

    // A retention cutoff strictly after every completion committed before the call. Retention
    // deletes only work completed strictly before its cutoff, and a database clock advances in
    // steps (SQL Server's SYSDATETIMEOFFSET() by about 4 ms): read straight after a completion,
    // it can still return the completion's own time. So wait on the database clock until it
    // passes the first reading, which no completion before the call can be later than.
    public async Task<DateTimeOffset> CutoffAfterCompletedWorkAsync()
    {
        DateTimeOffset completedBy = await DatabaseNowAsync();
        DateTimeOffset cutoff;
        do cutoff = await DatabaseNowAsync();
        while (cutoff <= completedBy);

        return cutoff;
    }

    // An id and a time as the storage DDL's columns hold them.
    protected virtual object Stored(Guid id) => id;

    protected virtual object Stored(DateTimeOffset time) => time;

    // Changes one retained row directly, as only another writer could: the assignments may use
    // @at, a time. Only the suite's fixed SQL is passed.
    public async Task SetAsync(
        string table,
        Guid messageId,
        string assignments,
        DateTimeOffset? at = null,
        DbTransaction? transaction = null
    )
    {
        await using var command = (transaction?.Connection ?? Reads).CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE {table} SET {assignments} WHERE message_id = @id";
        Bind(command, "id", Stored(messageId));
        if (at is { } time)
            Bind(command, "at", Stored(time));
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    // Every message id of the table, in the order this database gives them.
    public async Task<IReadOnlyList<Guid>> MessageIdsInOrderAsync(string table)
    {
        await using var command = Reads.CreateCommand();
        command.CommandText = $"SELECT message_id FROM {table} ORDER BY message_id";
        await using var reader = await command.ExecuteReaderAsync(
            TestContext.Current.CancellationToken
        );
        List<Guid> ids = [];
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            ids.Add(reader.GetGuid(0));

        return ids;
    }

    // Moves a claimed message's lease into the past on the database clock, without sleeping.
    public async Task ExpireOutboxLeaseAsync(Guid messageId) =>
        await SetAsync(
            OutboxTable,
            messageId,
            "lease_until = @at",
            (await DatabaseNowAsync()).AddSeconds(-1)
        );

    // Makes the database refuse every write that leaves a row outside the condition, until
    // AllowWritesAsync.
    public abstract Task RefuseWritesUnlessAsync(string table, string condition);

    public abstract Task AllowWritesAsync(string table);

    // Whether the driver reports that refusal, by the code of the check that raises it.
    public abstract bool IsRefusedWrite(DbException failure);

    // Whether the driver reports a row that a key or a unique index already has.
    public abstract bool IsUniqueViolation(DbException failure);

    // What refuses the dispatcher's own transaction inside one that the caller began with SQL text.
    public virtual Type TextualTransactionRefusal => typeof(InvalidOperationException);

    protected async Task ExecuteAsync(string sql)
    {
        await using var command = Reads.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static void Bind(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public abstract ValueTask DisposeAsync();
}
