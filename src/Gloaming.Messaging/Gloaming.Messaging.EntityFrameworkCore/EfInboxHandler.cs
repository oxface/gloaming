using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>An inbox handler whose local effects are tracked changes on the processing context.</summary>
/// <remarks>
/// Begin the processing step's transaction through this context, for example with
/// <see cref="EfInboxTransactionSource{TContext}"/>, or let this context join it, as
/// <see cref="EfInboxTransactionJoin{TContext}"/> does for the hosted worker. The delivery's
/// transaction must be the context's current one. The base class checks this before it calls
/// <see cref="HandleAsync(IncomingMessage, DbTransaction, CancellationToken)"/> and again after it
/// returns, and then saves the context in that transaction.
/// <para>
/// One instance gets all deliveries of a step of
/// <see cref="IInboxProcessor{TStore}.ProcessAsync"/>. From its second call on, in the same
/// step or a later one, the base class clears the context's change tracker first, because a
/// savepoint's rollback undoes rows but not what the context tracks. Entities that you keep from an
/// earlier call, or track between two steps, are then no longer tracked.
/// </para>
/// </remarks>
/// <typeparam name="TContext">The processing context, also the store key.</typeparam>
public abstract class EfInboxHandler<TContext> : IInboxHandler<TContext>
    where TContext : DbContext
{
    private bool _called;

    /// <summary>Binds the handler to its processing context.</summary>
    /// <param name="database">The scoped processing context.</param>
    protected EfInboxHandler(TContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        Database = database;
    }

    /// <summary>The processing context.</summary>
    protected TContext Database { get; }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The delivery's transaction is not this context's
    /// transaction, or the handler replaced or ended it.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the save, or the
    /// handler or the save ended after the cancellation with a cancellation of another token or an
    /// exception that has a <see cref="DbException"/> in its chain, or the save with another
    /// <see cref="DbUpdateException"/> or an <see cref="InvalidOperationException"/>, also when a
    /// save guard or an interceptor refused with it. That exception is the inner one, and the
    /// processing step doesn't record it: the next attempt records a refusal. Any other failure is
    /// thrown as it is, so the processing step records it. Roll the transaction back: the handler's
    /// writes can already be in it.</exception>
    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        RequireOwnTransaction(delivery.Transaction);

        if (_called)
            Database.ChangeTracker.Clear();

        _called = true;
        await DatabaseCancellation.AwaitAndTranslateAsync(HandleMessageAsync(), cancellationToken);
        RequireOwnTransaction(delivery.Transaction);

        // Rollback under cancellation must not depend on EF or the driver observing the token.
        cancellationToken.ThrowIfCancellationRequested();

        // After a cancellation, a save guard's refusal can't be told from EF's own report of a
        // cancelled command, so it is inside the cancellation and the next attempt records it.
        await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);

        // The handler and the save are virtual, and an override can throw before it returns its task.
        async Task HandleMessageAsync() =>
            await HandleAsync(delivery.Message, delivery.Transaction, cancellationToken);
        async Task<int> SaveAsync() => await Database.SaveChangesAsync(cancellationToken);
    }

    // Outside the delivery's transaction a write commits without the delivery, again on every retry.
    // The call before the handler covers what the handler saves itself, the call after it the base
    // class's save.
    private void RequireOwnTransaction(DbTransaction transaction)
    {
        if (!ReferenceEquals(CallerTransaction.FindOpen(Database)?.GetDbTransaction(), transaction))
            throw new InvalidOperationException(
                "Process the delivery in a transaction that the handler's context began or joined, and keep that transaction open."
            );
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
