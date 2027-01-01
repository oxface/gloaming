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

        // Around everything, the scopes and the context included. What a commit and a cleanup threw
        // comes back as a value and is not translated.
        var outcome = await DatabaseCancellation.AwaitAndTranslateAsync(RunAttemptsAsync(), token);

        if (outcome.CommitFailure is not null)
            throw notConfirmed(outcome.CommitFailure);

        // A cleanup failure cannot undo an acknowledged commit, so it is returned beside one, and
        // thrown when nothing was committed.
        if (outcome.CleanupFailure is not null && !outcome.Commit)
            ExceptionDispatchInfo.Throw(outcome.CleanupFailure);

        return outcome;

        async Task<Outcome<TResult>> RunAttemptsAsync()
        {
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

            // Inside a strategy that the caller runs, EF's strategies report no retries: the caller's
            // own repeats the whole operation. A strategy that doesn't retry has nothing to decide, and
            // the one scope is enough without it.
            return retries ? await RetryAsync(strategy, scope) : await AttemptAsync(scope, context);
        }

        // Runs the attempts inside the strategy, each in a scope of its own. The given scope keeps the
        // context that the strategy belongs to. The strategy decides only whether another attempt
        // starts: it can judge, wrap or lose what it is given, and can fail itself after the attempt
        // has committed. So what happened is recorded here, and decided on once it has ended.
        async Task<Outcome<TResult>> RetryAsync(
            IExecutionStrategy strategy,
            AsyncServiceScope scope
        )
        {
            // How the last attempt ended: one of the two, or neither when none has started.
            Outcome<TResult>? ended = null;
            ExceptionDispatchInfo? failed = null;
            bool cancelledAttempt = false;
            Exception? thrown = null;
            try
            {
                await strategy.ExecuteAsync(_ => AttemptOnceAsync(), token);
            }
            catch (Exception failure)
            {
                thrown = failure;
            }

            var cleanup = await DisposeAsync(null, scope);

            // 1. The outcome of a commit that has begun, or a result that nothing came after. What the
            //    strategy and the cleanup threw stands beside it.
            if (ended is not null && (ended.Commit || thrown is null))
                return ended with
                {
                    CleanupFailure = Combine(ended.CleanupFailure, thrown, cleanup),
                };

            // 2. The failure of an attempt that the caller cancelled: its own, or one that reports the
            //    cancellation.
            if (cancelledAttempt)
                failed!.Throw();

            // Beside a failed attempt, the cleanup's failure is dropped.
            var cause = ended is null ? thrown : Combine(ended.CleanupFailure, thrown, cleanup);

            // 3. The caller's cancellation between two attempts or after the last one. It is read from
            //    the token, and one that the strategy reports itself passes through.
            if (token.IsCancellationRequested)
                ExceptionDispatchInfo.Throw(
                    cause is OperationCanceledException own && own.CancellationToken == token
                        ? cause
                        : new OperationCanceledException(
                            "The caller cancelled the operation.",
                            cause ?? failed?.SourceException,
                            token
                        )
                );

            // 4. The failure of the last attempt as it occurred, also when it could not begin.
            failed?.Throw();

            // 5. The failure of the strategy itself.
            if (cause is not null)
                ExceptionDispatchInfo.Throw(cause);

            throw new InvalidOperationException("The execution strategy ran no attempt.");

            async Task AttemptOnceAsync()
            {
                // The operation has ended, and the strategy calls again after a failure of its own.
                if (ended is not null || cancelledAttempt)
                    return;

                failed = null;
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
                    cancelledAttempt = token.IsCancellationRequested;
                    if (!cancelledAttempt)
                        throw;
                }
            }
        }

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

                transaction = await CallerCancellation.AwaitAndTranslateAsync(
                    database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token),
                    token
                );
                ended = await operation(database, transaction, token);
                // The operation can end without observing the token, whatever its outcome.
                token.ThrowIfCancellationRequested();

                if (ended.Commit)
                    ended = ended with { CommitFailure = await CommitAsync(transaction) };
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
            return Combine(first, failure);
        }

        return first;
    }

    private static Exception? Combine(params IEnumerable<Exception?> failures)
    {
        var thrown = failures.OfType<Exception>().ToArray();
        return thrown.Length > 1 ? new AggregateException(thrown) : thrown.SingleOrDefault();
    }
}
