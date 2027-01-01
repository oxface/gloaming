using System.Runtime.ExceptionServices;
using System.Transactions;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// How an operation that owns its scope and transaction runs: a fresh scope and context, a
// ReadCommitted transaction, the operation, then commit and cleanup. When the context's execution
// strategy retries, it can run all of that again, until the commit begins.
internal static class OwnedTransaction
{
    // What an operation answers, whether that commits, and what the commit and cleanup then threw.
    internal sealed record Outcome<TResult>(TResult Result, bool Commit)
    {
        internal Exception? CommitFailure { get; init; }

        internal Exception? CleanupFailure { get; init; }
    }

    // A fresh context has no transaction and tracks nothing, and its connection is closed: an open one
    // can have a transaction begun as SQL text, inside which SqlClient would nest this one. resolve
    // builds the other services the operation uses, before that check, so that it also covers what
    // their construction did. It and operation run again in each attempt, so neither may keep anything
    // from an earlier one. notConfirmed names what the operation wrote when its commit fails.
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
        if (Transaction.Current is not null)
            throw new InvalidOperationException(ambientRefusal);

        token.ThrowIfCancellationRequested();

        var scope = scopes.CreateAsyncScope();
        IExecutionStrategy strategy;
        try
        {
            strategy = scope
                .ServiceProvider.GetRequiredService<TContext>()
                .Database.CreateExecutionStrategy();
        }
        catch
        {
            await DisposeAsync(null, scope);
            throw;
        }

        // Inside a strategy that the caller runs, EF's strategies report no retries: the caller's own
        // repeats the whole operation. A strategy that doesn't retry is left out, because it can wrap
        // a failure in an exception of its own.
        var outcome = strategy.RetriesOnFailure ? await RetryAsync() : await AttemptAsync(scope);

        // Only now, because the strategy judges every exception that it sees. It must not repeat a
        // commit that has begun, nor a cleanup.
        if (outcome.CommitFailure is not null)
            throw notConfirmed(outcome.CommitFailure);

        // A cleanup failure cannot undo an acknowledged commit, so it is returned beside one, and
        // thrown when nothing was committed.
        if (outcome.CleanupFailure is not null && !outcome.Commit)
            ExceptionDispatchInfo.Throw(outcome.CleanupFailure);

        return outcome;

        // The first scope keeps the context that the strategy belongs to, and each attempt gets one
        // of its own.
        async Task<Outcome<TResult>> RetryAsync()
        {
            Outcome<TResult> ended;
            try
            {
                ended = await DatabaseCancellation.AwaitAndTranslateAsync(ExecuteAsync(), token);
            }
            catch
            {
                await DisposeAsync(null, scope);
                throw;
            }

            var failure = await DisposeAsync(null, scope);
            return ended with { CleanupFailure = Both(ended.CleanupFailure, failure) };
        }

        async Task<Outcome<TResult>> ExecuteAsync() =>
            await strategy.ExecuteAsync(_ => AttemptAsync(scopes.CreateAsyncScope()), token);

        async Task<Outcome<TResult>> AttemptAsync(AsyncServiceScope attempt)
        {
            IDbContextTransaction? transaction = null;
            Outcome<TResult> ended;
            try
            {
                var database = attempt.ServiceProvider.GetRequiredService<TContext>();
                resolve?.Invoke(attempt.ServiceProvider);
                if (
                    database.Database.GetDbConnection().State != System.Data.ConnectionState.Closed
                    || database.Database.GetEnlistedTransaction() is not null
                    || database.Database.CurrentTransaction is not null
                    || database.ChangeTracker.Entries().Any()
                )
                    throw new InvalidOperationException(staleRefusal);

                // Not around the commit: once it has begun, a failure means not confirmed.
                ended = await DatabaseCancellation.AwaitAndTranslateAsync(OperateAsync(), token);
                // The operation can end without observing the token, whatever its outcome.
                token.ThrowIfCancellationRequested();

                if (ended.Commit)
                    ended = ended with { CommitFailure = await CommitAsync(transaction!) };

                async Task<Outcome<TResult>> OperateAsync()
                {
                    transaction = await CallerCancellation.AwaitAndTranslateAsync(
                        database.Database.BeginTransactionAsync(
                            IsolationLevel.ReadCommitted,
                            token
                        ),
                        token
                    );
                    return await operation(database, transaction, token);
                }
            }
            catch
            {
                // Keep the operation's failure primary if cleanup also fails.
                await DisposeAsync(transaction, attempt);
                throw;
            }

            return ended with
            {
                CleanupFailure = await DisposeAsync(transaction, attempt),
            };
        }
    }

    // Takes no token: the caller has checked its own, and a commit that has begun runs to its
    // outcome, so only a failure leaves that outcome unknown. Returns that failure.
    private static async Task<Exception?> CommitAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
            return null;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }

    // Attempts both disposals and returns what they threw.
    private static async Task<Exception?> DisposeAsync(
        IDbContextTransaction? transaction,
        AsyncServiceScope scope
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
            await scope.DisposeAsync();
        }
        catch (Exception failure)
        {
            return Both(first, failure);
        }

        return first;
    }

    private static Exception? Both(Exception? first, Exception? second) =>
        first is null ? second
        : second is null ? first
        : new AggregateException(first, second);
}
