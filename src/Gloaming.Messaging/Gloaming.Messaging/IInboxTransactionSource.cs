namespace Gloaming.Messaging;

/// <summary>Begins the transaction one inbox processing step runs in.</summary>
/// <remarks>
/// The optional Hosting worker resolves the source in each attempt's scope, begins one
/// transaction, passes it to <see cref="IInboxProcessor{TStore}.ProcessNextAsync"/>, commits it
/// when the step returns and disposes it either way. It runs neither the step nor the commit a
/// second time. The subscription's handler must work in the same transaction. The EF adapter's
/// <c>EfInboxTransactionSource&lt;TContext&gt;</c> begins it through a scoped context, so EF's
/// transaction interceptors see the begin and the commit.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public interface IInboxTransactionSource<TStore>
{
    /// <summary>Begins a transaction for one processing step, ReadCommitted on PostgreSQL and SQL
    /// Server.</summary>
    /// <param name="cancellationToken">Cancels beginning the transaction.</param>
    /// <returns>The begun transaction.</returns>
    Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken);
}
