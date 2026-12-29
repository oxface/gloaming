namespace Gloaming.Messaging;

/// <summary>Lets the services of one delivery's scope work in the transaction of its processing
/// step.</summary>
/// <remarks>
/// <para>
/// The optional Hosting worker, registered with a batch size above 1, gives each delivery a scope of
/// its own. In that scope it resolves the join, if one is registered, and awaits it before it
/// resolves the subscription's handler. A store whose handlers write on
/// <see cref="InboxDelivery.Transaction"/> alone needs no join. The EF adapter's
/// <c>EfInboxTransactionJoin&lt;TContext&gt;</c> lets the scope's context join.
/// </para>
/// <para>
/// A join of your own can establish what the scope needs from the message first, such as the tenant
/// after your own admission, and then call the adapter's. The message's metadata grants no
/// authority.
/// </para>
/// <para>
/// An exception is no failure of the delivery: nothing is recorded, and the worker rolls the whole
/// step back and logs it with the delivery's identity. No failure policy ends that, so the delivery
/// stays first in the queue and holds back those behind it until the cause is gone. Throw only for a
/// cause outside the message, or one that an operator must repair. Refuse a message in the handler,
/// where the failure is recorded.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxTransactionJoin<TStore>
{
    /// <summary>Makes the scope's services work in the delivery's transaction, without ending
    /// it.</summary>
    /// <param name="delivery">The rebuilt message and the step's transaction.</param>
    /// <param name="cancellationToken">The step's token.</param>
    /// <returns>A task that completes when the scope's services are in the transaction.</returns>
    Task JoinAsync(InboxDelivery delivery, CancellationToken cancellationToken);
}
