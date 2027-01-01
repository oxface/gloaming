namespace Gloaming.Messaging;

/// <summary>Begins the transaction that one inbox processing step, one release of due intents, one
/// planning of a recurring generation or one batch of retention runs in.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in each attempt's scope, begins one
/// transaction, passes it to <see cref="IInboxProcessor{TStore}.ProcessAsync"/>, commits it
/// when the step returns and disposes it either way. It runs neither the step nor the commit a
/// second time. The subscription's handler must work in the same transaction. The EF adapter's
/// <c>EfInboxTransactionSource&lt;TContext&gt;</c> begins it through a scoped context, so EF's
/// transaction interceptors see the begin and the commit.
/// The due-intent worker and the recurring-intent worker use the source of their store in the same way,
/// for <see cref="IDueIntents{TStore}.ReleaseAsync"/> and
/// <see cref="IRecurringIntents{TStore}.PlanAsync"/> in place of the step, and so do the retention
/// workers, for one batch of their role.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox, inbox, due-intent or
/// recurring-intent registration.</typeparam>
public interface IInboxTransactionSource<TStore>
{
    /// <summary>Begins a transaction for one step, release, planning or batch of retention,
    /// ReadCommitted on PostgreSQL and SQL Server.</summary>
    /// <param name="cancellationToken">Cancels beginning the transaction.</param>
    /// <returns>The begun transaction.</returns>
    Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken);
}
