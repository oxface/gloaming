using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.TestSupport;

// One dispatch or processing step as the Hosting workers run it, and dead-letter calls each in its
// own committed context transaction, for suites that drive the roles directly.
public static class MessagingSteps
{
    // Opens the scope's context connection through EF, as the worker's connection source does, and
    // dispatches one message. A connection the scope already opened is reused.
    public static async Task<OutboxDispatchResult> DispatchOneAsync<TContext>(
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
            .DispatchAsync(connection, 1, cancellationToken);
    }

    // Dispatches one message on the context's connection, opening it through EF first when it is
    // closed.
    public static async Task<OutboxDispatchResult> DispatchOneAsync<TContext>(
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
        return await dispatcher.DispatchAsync(connection, 1, cancellationToken);
    }

    // Runs the subscription's keyed handler in a context transaction that commits when the step
    // returns.
    public static async Task<InboxProcessingResult> ProcessOneAsync<TContext>(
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
            .ProcessAsync(
                transaction.Transaction,
                subscriptionKey,
                services.GetRequiredKeyedService<IInboxHandler<TContext>>(subscriptionKey),
                batchSize: 1,
                cancellationToken
            );
        await transaction.CommitAsync();
        return result;
    }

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

    // The registered outbox dead-letter reader, each call in its own committed transaction.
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

    // The registered inbox dead-letter reader, each call in its own committed transaction.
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

    // Runs one operation in a transaction begun through the context, committing when it returns; an
    // exception rolls it back.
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
