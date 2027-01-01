using System.Data;
using System.Data.Common;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>The inbox transaction source for a store keyed by its scoped context.</summary>
/// <remarks>
/// Each call begins a ReadCommitted transaction through the context, so EF's transaction
/// interceptors see the begin and the commit, and an <see cref="EfInboxHandler{TContext}"/>
/// on the same scoped context works in it. The commit ignores cancellation. The context's connection
/// must be closed: one that is already open can have a transaction begun as SQL text, which not every
/// driver notices. Register it with
/// <see cref="EfMessagingServiceCollectionExtensions.AddEfInboxTransactionSource{TContext}"/>.
/// </remarks>
/// <typeparam name="TContext">The scoped context, which is also the store key.</typeparam>
public sealed class EfInboxTransactionSource<TContext> : IInboxTransactionSource<TContext>
    where TContext : DbContext
{
    private readonly TContext _database;

    /// <summary>Binds the source to the attempt scope's context.</summary>
    /// <param name="database">The context each call begins a transaction on.</param>
    public EfInboxTransactionSource(TContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        _database = database;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's connection is not closed, as it is
    /// while the context has a transaction, or the context is enlisted in one.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the transaction
    /// began. The exception of EF or the driver, if there was one, is the inner exception. SQLite
    /// doesn't interrupt a wait for the write lock: there the call ends only when the lock is released
    /// or the command timeout passes.</exception>
    public async Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        // Inside a transaction begun as SQL text, SqlClient would nest this one: its commit stores
        // nothing and its rollback ends both. EF itself refuses an enlisted context.
        if (_database.Database.GetDbConnection().State != ConnectionState.Closed)
            throw new InvalidOperationException(
                "The inbox transaction source begins its transaction on the context's closed connection; use a context whose connection is closed."
            );

        return new ContextTransaction(
            await CallerCancellation.AwaitAndTranslateAsync(
                _database.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    cancellationToken
                ),
                cancellationToken
            )
        );
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context has an execution strategy that retries,
    /// such as that of <c>EnableRetryOnFailure</c>. EF refuses the queries and saves of a handler in a
    /// transaction that was begun outside such a strategy.</exception>
    public void VerifyInboxStep()
    {
        if (_database.Database.CreateExecutionStrategy().RetriesOnFailure)
            throw new InvalidOperationException(
                $"The inbox worker can't run with a retrying execution strategy on {typeof(TContext).Name}: EF would refuse the queries and saves of its handlers, and each refusal would count against the delivery. Configure this context without one in the host that runs the worker: remove EnableRetryOnFailure or your own strategy, or turn retries off where the provider or an integration turns them on by default. The worker tries a failed delivery again without them."
            );
    }

    private sealed class ContextTransaction(IDbContextTransaction transaction) : IInboxTransaction
    {
        public DbTransaction Transaction => transaction.GetDbTransaction();

        public Task CommitAsync() => transaction.CommitAsync(CancellationToken.None);

        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
