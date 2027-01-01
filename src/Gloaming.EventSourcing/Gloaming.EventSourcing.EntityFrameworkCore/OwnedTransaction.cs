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
        TContext context;
        IExecutionStrategy strategy;
        bool retries;
        try
        {
            context = scope.ServiceProvider.GetRequiredService<TContext>();
            strategy = context.Database.CreateExecutionStrategy();
            retries = strategy.RetriesOnFailure;
        }
        catch
        {
            await DisposeAsync(null, scope);
            throw;
        }

        // Inside a strategy that the caller runs, EF's strategies report no retries: the caller's own
        // repeats the whole operation. A strategy that doesn't retry is left out, because it can wrap
        // a failure in an exception of its own.
        var outcome = retries ? await RetryAsync() : await AttemptAsync(scope, context);

        if (outcome.CommitFailure is not null)
            throw notConfirmed(outcome.CommitFailure);

        // A cleanup failure cannot undo an acknowledged commit, so it is returned beside one, and
        // thrown when nothing was committed.
        if (outcome.CleanupFailure is not null && !outcome.Commit)
            ExceptionDispatchInfo.Throw(outcome.CleanupFailure);

        return outcome;

        // Runs the attempts inside the strategy, each in a scope of its own. The first scope keeps the
        // context that the strategy belongs to. The strategy decides only whether another attempt
        // starts. How the operation ended is kept here, because a strategy can judge, wrap or lose
        // what it is given, and can fail itself after the attempt has committed. For the same reason a
        // cancellation is read from the caller's token, not from what the strategy throws.
        async Task<Outcome<TResult>> RetryAsync()
        {
            Outcome<TResult>? ended = null;
            ExceptionDispatchInfo? failed = null;
            bool cancelled = false;
            Exception? fault = null;
            try
            {
                await strategy.ExecuteAsync(_ => AttemptOnceAsync(), token);
            }
            catch (Exception thrown)
            {
                // EF's exception for exhausted retries only wraps what the strategy gave up on. The
                // caller gets that failure wherever the attempt failed, also at its begin.
                fault = thrown is RetryLimitExceededException { InnerException: { } last }
                    ? last
                    : thrown;
            }

            var cleanup = await DisposeAsync(null, scope);
            if (ended is not null)
            {
                // Without a commit this failure is thrown, so the caller's cancellation stays one.
                if (fault is not null && !ended.Commit && token.IsCancellationRequested)
                    fault = AsCancellation(fault);

                return ended with
                {
                    CleanupFailure = Both(Both(ended.CleanupFailure, fault), cleanup),
                };
            }

            // An attempt that failed after the cancellation has reported it, or a failure of its own.
            // Otherwise the cancellation came between two attempts or after the last one.
            if (!cancelled && token.IsCancellationRequested)
                ExceptionDispatchInfo.Throw(AsCancellation(fault ?? failed?.SourceException));

            failed?.Throw();
            if (fault is not null)
                ExceptionDispatchInfo.Throw(fault);

            throw new InvalidOperationException("The execution strategy ran no attempt.");

            async Task AttemptOnceAsync()
            {
                // The operation has ended, and the strategy calls again after a failure of its own.
                if (ended is not null || cancelled)
                    return;

                try
                {
                    // Before the scope, because the application's code runs as it is created.
                    token.ThrowIfCancellationRequested();
                    ended = await AttemptAsync(scopes.CreateAsyncScope(), null);
                }
                catch (Exception failure)
                {
                    failed = ExceptionDispatchInfo.Capture(failure);
                    // After a cancellation no attempt may follow, so the strategy doesn't see it.
                    cancelled = token.IsCancellationRequested;
                    if (!cancelled)
                        throw;
                }
            }
        }

        Exception AsCancellation(Exception? failure) =>
            failure is OperationCanceledException reported && reported.CancellationToken == token
                ? failure
                : new OperationCanceledException(
                    "The caller cancelled the operation.",
                    failure,
                    token
                );

        // Disposes the scope that it is given, in which it resolves the context unless it has one.
        async Task<Outcome<TResult>> AttemptAsync(AsyncServiceScope attempt, TContext? resolved)
        {
            IDbContextTransaction? transaction = null;
            Outcome<TResult> ended;
            try
            {
                var database = resolved ?? attempt.ServiceProvider.GetRequiredService<TContext>();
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
