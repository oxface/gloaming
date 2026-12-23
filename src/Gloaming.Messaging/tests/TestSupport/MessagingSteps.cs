using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.TestSupport;

/// <summary>One dispatch or processing step as the Hosting workers run it, and dead-letter calls
/// each in its own committed context transaction, for suites that drive the roles directly.</summary>
public static class MessagingSteps
{
    /// <summary>Opens the scope's context connection through EF, as the worker's connection source does, and
    /// dispatches one message. A connection the scope already opened is reused.</summary>
    public static async Task<OutboxDispatchResult> DispatchNextAsync<TContext>(
        this IServiceProvider services,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        var database = services.GetRequiredService<TContext>();
        var connection = database.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await database.OpenDispatchConnectionAsync(cancellationToken);
        return await services
            .GetRequiredService<IOutboxDispatcher<TContext>>()
            .DispatchNextAsync(connection, cancellationToken);
    }

    /// <summary>Dispatches one message on the context's connection, opening it through EF first
    /// when it is closed.</summary>
    public static async Task<OutboxDispatchResult> DispatchNextAsync<TContext>(
        this IOutboxDispatcher<TContext> dispatcher,
        TContext database,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(database);
        var connection = database.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await database.OpenDispatchConnectionAsync(cancellationToken);
        return await dispatcher.DispatchNextAsync(connection, cancellationToken);
    }

    /// <summary>Runs the subscription's keyed handler in a context transaction that commits when the
    /// step returns.</summary>
    public static async Task<InboxProcessingResult> ProcessNextAsync<TContext>(
        this IServiceProvider services,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        await using var transaction = await new EfInboxTransactionSource<TContext>(
            services.GetRequiredService<TContext>()
        ).BeginAsync(cancellationToken);
        var result = await services
            .GetRequiredService<IInboxProcessor<TContext>>()
            .ProcessNextAsync(
                transaction.Transaction,
                subscriptionKey,
                services.GetRequiredKeyedService<IInboxHandler<TContext>>(subscriptionKey),
                cancellationToken
            );
        await transaction.CommitAsync();
        return result;
    }

    /// <summary>Receives one message in its own committed context transaction.</summary>
    public static Task<InboxReceiveResult> ReceiveAsync<TContext>(
        this IServiceProvider services,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        return services
            .GetRequiredService<TContext>()
            .InTransactionAsync(
                transaction =>
                    services
                        .GetRequiredService<IInbox<TContext>>()
                        .ReceiveAsync(transaction, subscriptionKey, message, cancellationToken),
                cancellationToken
            );
    }

    /// <summary>The registered outbox dead-letter reader, each call in its own committed transaction.</summary>
    public static CommittedOutboxDeadLetters<TContext> OutboxDeadLetters<TContext>(
        this IServiceProvider services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        return new(
            services.GetRequiredService<TContext>(),
            services.GetRequiredService<IOutboxDeadLetters<TContext>>()
        );
    }

    /// <summary>The registered inbox dead-letter reader, each call in its own committed transaction.</summary>
    public static CommittedInboxDeadLetters<TContext> InboxDeadLetters<TContext>(
        this IServiceProvider services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        return new(
            services.GetRequiredService<TContext>(),
            services.GetRequiredService<IInboxDeadLetters<TContext>>()
        );
    }

    /// <summary>Runs one operation in a transaction begun through the context, committing when it
    /// returns; an exception rolls it back.</summary>
    public static async Task<T> InTransactionAsync<T>(
        this DbContext database,
        Func<DbTransaction, Task<T>> operation,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(operation);
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var result = await operation(transaction.GetDbTransaction());
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}

/// <summary>Outbox dead-letter calls, each in its own committed context transaction.</summary>
public sealed class CommittedOutboxDeadLetters<TContext>(
    TContext database,
    IOutboxDeadLetters<TContext> letters
)
    where TContext : DbContext
{
    /// <summary>Lists one route's dead letters.</summary>
    public Task<DeadLetterPage<OutboxDeadLetter>> ListAsync(
        string routeKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction => letters.ListAsync(transaction, routeKey, query, cancellationToken),
            cancellationToken
        );

    /// <summary>Reads one dead letter.</summary>
    public Task<OutboxDeadLetter?> GetAsync(
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction => letters.GetAsync(transaction, routeKey, messageId, cancellationToken),
            cancellationToken
        );

    /// <summary>Retries one dead letter.</summary>
    public Task<DeadLetterRedriveResult> RetryAsync(
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.RetryAsync(
                    transaction,
                    routeKey,
                    messageId,
                    expectedRevision,
                    cancellationToken
                ),
            cancellationToken
        );
}

/// <summary>Inbox dead-letter calls, each in its own committed context transaction.</summary>
public sealed class CommittedInboxDeadLetters<TContext>(
    TContext database,
    IInboxDeadLetters<TContext> letters
)
    where TContext : DbContext
{
    /// <summary>Lists one subscription and producer's dead letters.</summary>
    public Task<DeadLetterPage<InboxDeadLetter>> ListAsync(
        string subscriptionKey,
        string producerKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.ListAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    query,
                    cancellationToken
                ),
            cancellationToken
        );

    /// <summary>Reads one dead letter.</summary>
    public Task<InboxDeadLetter?> GetAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.GetAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    messageId,
                    cancellationToken
                ),
            cancellationToken
        );

    /// <summary>Retries one dead letter.</summary>
    public Task<DeadLetterRedriveResult> RetryAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.RetryAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    messageId,
                    expectedReceiptId,
                    expectedRevision,
                    cancellationToken
                ),
            cancellationToken
        );
}

/// <summary>A transaction no storage call may touch, for proofs that arguments are rejected first.</summary>
public sealed class UntouchableTransaction : DbTransaction
{
    /// <inheritdoc />
    public override System.Data.IsolationLevel IsolationLevel => throw Touched();

    /// <inheritdoc />
    protected override DbConnection DbConnection => throw Touched();

    /// <inheritdoc />
    public override void Commit() => throw Touched();

    /// <inheritdoc />
    public override void Rollback() => throw Touched();

    private static InvalidOperationException Touched() =>
        new("The operation touched the transaction before rejecting its arguments.");
}
