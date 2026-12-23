using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>An inbox handler whose local effects are tracked changes on the processing context.</summary>
/// <remarks>
/// Begin the processing step's transaction through this context, for example with
/// <see cref="EfInboxTransactionSource{TContext}"/>; the delivery's transaction must be
/// the context's own, so no adoption with <c>UseTransaction</c> is needed and EF's interceptors keep
/// running. After <see cref="HandleAsync(IncomingMessage, DbTransaction, CancellationToken)"/> returns, the base class
/// saves the context in that transaction.
/// </remarks>
/// <typeparam name="TContext">The processing context, also the store key.</typeparam>
/// <param name="database">The scoped processing context.</param>
public abstract class EfInboxHandler<TContext>(TContext database) : IInboxHandler<TContext>
    where TContext : DbContext
{
    /// <summary>The processing context.</summary>
    protected TContext Database { get; } =
        database ?? throw new ArgumentNullException(nameof(database));

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The delivery's transaction is not this context's
    /// transaction, or the handler replaced or ended it.</exception>
    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var transaction = Database.Database.CurrentTransaction;
        if (!ReferenceEquals(transaction?.GetDbTransaction(), delivery.Transaction))
            throw new InvalidOperationException(
                "Process the delivery in a transaction begun through the handler's context."
            );

        await HandleAsync(delivery.Message, delivery.Transaction, cancellationToken);
        // EF keeps its wrapper when the native transaction ends underneath it, and where EF sets
        // no savepoint around its save, that save can then run in autocommit. SqlClient and
        // Microsoft.Data.Sqlite clear the ended transaction's connection, as does Npgsql once the
        // connection was closed. After a commit or rollback, Npgsql keeps it and refuses the save.
        if (
            !ReferenceEquals(Database.Database.CurrentTransaction, transaction)
            || delivery.Transaction.Connection is null
        )
            throw new InvalidOperationException(
                "Inbox handlers must retain the processing step's transaction."
            );

        // Rollback under cancellation must not depend on EF or Npgsql observing the token.
        cancellationToken.ThrowIfCancellationRequested();
        await Database.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Stages local effects on <see cref="Database"/>; the base class saves them.</summary>
    /// <param name="message">The rebuilt envelope; its metadata grants no authority.</param>
    /// <param name="transaction">The context's transaction, for an outbox reply or other ADO.NET
    /// writes that must commit with the delivery.</param>
    /// <param name="cancellationToken">The step's token.</param>
    /// <returns>A task that completes when the effects are staged.</returns>
    protected abstract Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    );
}
