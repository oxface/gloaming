using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Lets the context of a delivery's scope work in the transaction of its processing
/// step.</summary>
/// <remarks>
/// The join puts the context on the step's connection and in its transaction, so an
/// <see cref="EfInboxHandler{TContext}"/> on the same scoped context works in it. The connection and
/// the transaction stay their owner's: disposing the context closes neither. EF's transaction
/// interceptors see the begin and the commit on the context that began the transaction. On this one
/// they see <c>TransactionUsed</c> instead. Register it with
/// <see cref="EfMessagingServiceCollectionExtensions.AddEfInboxTransactionSource{TContext}"/>.
/// </remarks>
/// <typeparam name="TContext">The scoped context, which is also the store key.</typeparam>
public sealed class EfInboxTransactionJoin<TContext> : IInboxTransactionJoin<TContext>
    where TContext : DbContext
{
    private readonly TContext _database;

    /// <summary>Binds the join to the delivery scope's context.</summary>
    /// <param name="database">The context that joins the transaction.</param>
    /// <exception cref="InvalidOperationException">The context comes from a pool.</exception>
    public EfInboxTransactionJoin(TContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        // The pool would keep the step's connection on the context and give it to the next user. The
        // worker resolves the join as it starts, so a pooled registration is refused there.
        try
        {
            CallerTransaction.RequireUnpooled(database);
        }
        catch (InvalidOperationException refusal)
        {
            throw new InvalidOperationException(
                $"A pooled {typeof(TContext).Name} can't join the transaction of an inbox processing step. Register it with AddDbContext in the host that runs the inbox worker, or give the worker a batch size of 1.",
                refusal
            );
        }

        _database = database;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The delivery's transaction has ended, an ambient
    /// transaction is current, the context's own connection is open and isn't the transaction's, or an
    /// interceptor of the context refuses the transaction, as row security does for one of another
    /// tenant.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the context had
    /// joined. The exception of EF or the driver, if there was one, is the inner
    /// exception.</exception>
    public Task JoinAsync(InboxDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        return CallerTransaction.JoinAsync(_database, delivery.Transaction, cancellationToken);
    }
}
