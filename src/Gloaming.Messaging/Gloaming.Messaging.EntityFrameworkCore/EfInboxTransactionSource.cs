using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>The inbox transaction source for a store keyed by its scoped context.</summary>
/// <remarks>
/// Each call begins a ReadCommitted transaction through the context, so EF's transaction
/// interceptors see the begin and the commit, and an <see cref="EfInboxHandler{TContext}"/>
/// on the same scoped context works in it. The commit ignores cancellation. Register it scoped for
/// the context:
/// <c>services.AddScoped&lt;IInboxTransactionSource&lt;TContext&gt;, EfInboxTransactionSource&lt;TContext&gt;&gt;()</c>.
/// </remarks>
/// <typeparam name="TContext">The scoped context, which is also the store key.</typeparam>
public sealed class EfInboxTransactionSource<TContext> : IInboxTransactionSource<TContext>
    where TContext : DbContext
{
    private readonly TContext database;

    /// <summary>Binds the source to the attempt scope's context.</summary>
    /// <param name="database">The context each call begins a transaction on.</param>
    public EfInboxTransactionSource(TContext database)
    {
        ArgumentNullException.ThrowIfNull(database);
        this.database = database;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context already has a transaction.</exception>
    public async Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        if (database.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "Inbox processing begins its own transaction on a context without one."
            );

        return new ContextTransaction(
            await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            )
        );
    }

    private sealed class ContextTransaction(IDbContextTransaction transaction) : IInboxTransaction
    {
        public DbTransaction Transaction => transaction.GetDbTransaction();

        public Task CommitAsync() => transaction.CommitAsync(CancellationToken.None);

        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
