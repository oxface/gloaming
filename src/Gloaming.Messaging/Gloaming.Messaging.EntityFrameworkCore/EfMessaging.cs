using System.Data;
using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Supplies a context's connection and transactions to the storage-neutral messaging roles.</summary>
/// <remarks>
/// Enqueue, intake, dead-letter operations and the processing step take the caller's transaction: an EF
/// caller begins it through the context, so EF transaction interceptors run, and passes
/// <c>GetDbTransaction()</c>. The dispatcher begins its own transactions on an open connection; open it
/// with <see cref="OpenDispatchConnectionAsync(DbContext, CancellationToken)"/>. The other members are
/// ready-made bodies for the optional Hosting workers.
/// </remarks>
public static class EfMessaging
{
    /// <summary>Opens the context's closed connection through EF for one outbox dispatch call.</summary>
    /// <remarks>
    /// Opening through the context runs EF's connection interceptors, such as <c>UseRls</c> tenant setup
    /// under connection scope, before the dispatcher sends anything. The dispatcher then begins its
    /// transactions on the connection with ADO.NET, so EF's transaction interceptors don't run for them.
    /// The connection stays open until the context closes or is disposed.
    /// </remarks>
    /// <param name="database">A context whose connection is closed and that has no transaction.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The context's open native connection.</returns>
    /// <exception cref="InvalidOperationException">The connection is already open, or a context, enlisted
    /// or ambient transaction exists.</exception>
    public static async Task<DbConnection> OpenDispatchConnectionAsync(
        this DbContext database,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);

        var connection = database.Database.GetDbConnection();
        if (
            connection.State != ConnectionState.Closed
            || database.Database.CurrentTransaction is not null
            || database.Database.GetEnlistedTransaction() is not null
            || Transaction.Current is not null
        )
            throw new InvalidOperationException(
                "Dispatch opens the context's closed connection; use a context without an open connection or a context, enlisted or ambient transaction."
            );

        await database.Database.OpenConnectionAsync(cancellationToken);
        return connection;
    }

    /// <summary>The outbox worker's connection body for a scoped context.</summary>
    /// <typeparam name="TContext">The scoped context whose connection the attempt dispatches on.</typeparam>
    /// <param name="services">The attempt scope's services.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The context's open native connection, closed when the scope disposes the context.</returns>
    public static Task<DbConnection> OpenDispatchConnectionAsync<TContext>(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        return services
            .GetRequiredService<TContext>()
            .OpenDispatchConnectionAsync(cancellationToken);
    }

    /// <summary>The inbox worker's transaction body for a scoped context.</summary>
    /// <remarks>Begins a ReadCommitted transaction through the context, runs the step and commits when it
    /// returns. An exception from the step disposes the transaction, which rolls it back. The commit ignores
    /// the token and its exception propagates unchanged; a lost response does not establish rollback.</remarks>
    /// <typeparam name="TContext">The scoped context the step and its handler use.</typeparam>
    /// <param name="services">The attempt scope's services.</param>
    /// <param name="step">The processing step.</param>
    /// <param name="cancellationToken">Cancels beginning the transaction.</param>
    /// <returns>The committed step's result.</returns>
    /// <exception cref="InvalidOperationException">The context already has a transaction.</exception>
    public static async Task<InboxProcessingResult> ProcessInTransactionAsync<TContext>(
        IServiceProvider services,
        Func<DbTransaction, Task<InboxProcessingResult>> step,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(step);

        var database = services.GetRequiredService<TContext>();
        if (database.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "Inbox processing begins its own transaction on a context without one."
            );

        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var result = await step(transaction.GetDbTransaction());
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }
}
