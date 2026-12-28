using System.Runtime.ExceptionServices;
using System.Transactions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// How an operation that owns its scope and transaction runs: a fresh scope and context, a
// ReadCommitted transaction, the operation, then commit and cleanup.
internal static class OwnedTransaction
{
    // What an operation answers, whether that commits, and what cleanup then threw.
    internal sealed record Outcome<TResult>(TResult Result, bool Commit)
    {
        internal Exception? CleanupFailure { get; init; }
    }

    // A fresh context has no transaction and tracks nothing, and its connection is closed: an open one
    // can have a transaction begun as SQL text, inside which SqlClient would nest this one. resolve
    // builds the other services the operation uses, before that check, so that it also covers what
    // their construction did. notConfirmed names what the operation wrote when its commit fails.
    internal static async Task<Outcome<TResult>> RunAsync<TContext, TResult>(
        IServiceScopeFactory scopes,
        string ambientRefusal,
        string staleRefusal,
        Action<IServiceProvider>? resolve,
        Func<TContext, IDbContextTransaction, CancellationToken, Task<Outcome<TResult>>> operation,
        Func<Exception, CommitNotConfirmedException> notConfirmed,
        CancellationToken token
    )
        where TContext : DbContext
    {
        AsyncServiceScope? scope = null;
        IDbContextTransaction? transaction = null;
        Outcome<TResult> outcome;
        try
        {
            if (Transaction.Current is not null)
                throw new InvalidOperationException(ambientRefusal);

            token.ThrowIfCancellationRequested();
            scope = scopes.CreateAsyncScope();
            var database = scope.Value.ServiceProvider.GetRequiredService<TContext>();
            resolve?.Invoke(scope.Value.ServiceProvider);
            if (
                database.Database.GetDbConnection().State != System.Data.ConnectionState.Closed
                || database.Database.GetEnlistedTransaction() is not null
                || database.Database.CurrentTransaction is not null
                || database.ChangeTracker.Entries().Any()
            )
                throw new InvalidOperationException(staleRefusal);

            // Not around the commit: once it has begun, a failure means not confirmed.
            outcome = await DatabaseCancellation.RunAsync(
                async caller =>
                {
                    transaction = await CallerCancellation.AwaitAndTranslateAsync(
                        database.Database.BeginTransactionAsync(
                            IsolationLevel.ReadCommitted,
                            caller
                        ),
                        caller
                    );
                    return await operation(database, transaction, caller);
                },
                token
            );
            // The operation can end without observing the token, whatever its outcome.
            token.ThrowIfCancellationRequested();
            if (outcome.Commit)
                await CommitAsync(transaction!, notConfirmed);
        }
        catch
        {
            // Keep the operation's failure primary if cleanup also fails.
            await DisposeAsync(transaction, scope);
            throw;
        }

        // A cleanup failure cannot undo an acknowledged commit, so it is returned beside one, and
        // thrown when nothing was committed.
        var failure = await DisposeAsync(transaction, scope);
        if (failure is not null && !outcome.Commit)
            ExceptionDispatchInfo.Throw(failure);

        return outcome with
        {
            CleanupFailure = failure,
        };
    }

    // Takes no token: the caller has checked its own, and a commit that has begun runs to its
    // outcome, so only a failure leaves that outcome unknown.
    private static async Task CommitAsync(
        IDbContextTransaction transaction,
        Func<Exception, CommitNotConfirmedException> notConfirmed
    )
    {
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception failure)
        {
            throw notConfirmed(failure);
        }
    }

    // Attempts both disposals and returns what they threw.
    private static async Task<Exception?> DisposeAsync(
        IDbContextTransaction? transaction,
        AsyncServiceScope? scope
    )
    {
        Exception? first = null;
        try
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
        }
        catch (Exception failure)
        {
            first = failure;
        }

        try
        {
            if (scope is { } created)
                await created.DisposeAsync();
        }
        catch (Exception failure)
        {
            return first is null ? failure : new AggregateException(first, failure);
        }

        return first;
    }
}
