using System.Data.Common;
using System.Transactions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>
/// Projection turns and activation over a committed feed, each in a fresh scope, context and
/// transaction that the runner owns: it saves the reducer's EF output and commits it with the
/// checkpoint. No worker or retry loop is installed.
/// </summary>
/// <remarks>
/// The runner works with any database package's <see cref="EventFeed"/>. It begins a
/// ReadCommitted transaction through the context (SQLite runs every transaction serializable),
/// passes the native transaction to the feed, and commits only an
/// <see cref="ProjectionTurnStatus.Applied"/> turn or an <see cref="ActivationStatus.Activated"/>
/// activation. A failure, cancellation or unacknowledged commit is returned as
/// <see cref="ProjectionTurnStatus.Failed"/>, <see cref="ProjectionTurnStatus.Cancelled"/> or
/// <see cref="ProjectionTurnStatus.Indeterminate"/> once the transaction and scope are disposed;
/// a cleanup failure never erases an acknowledged commit.
/// </remarks>
/// <typeparam name="TContext">The context the runner resolves from each fresh scope.</typeparam>
public sealed class ProjectionRunner<TContext>
    where TContext : DbContext
{
    private readonly IServiceScopeFactory scopes;
    private readonly EventFeed feed;

    /// <summary>Uses consumer-established fresh scopes and an installed feed.</summary>
    /// <param name="scopes">Creates the scope each operation resolves its context from; the
    /// factory establishes any operation context the context needs.</param>
    /// <param name="feed">The database package's feed.</param>
    public ProjectionRunner(IServiceScopeFactory scopes, EventFeed feed)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(feed);

        this.scopes = scopes;
        this.feed = feed;
    }

    /// <summary>
    /// Applies one page and checkpoint in one owned transaction; a turn with no events and
    /// unchanged progress commits nothing. The reducer writes generation-qualified rows in the
    /// turn's transaction, through the context (staged or saved) or through SQL on its connection;
    /// it must not end that transaction, append source facts or perform external effects. The
    /// turn then saves what is still staged, under the context's own change-detection setting.
    /// Failed scopes are discarded and no retry is automatic.
    /// </summary>
    /// <param name="generation">The generation to advance.</param>
    /// <param name="projection">The reducer that writes a page's output.</param>
    /// <param name="limits">The page's event and byte bounds.</param>
    /// <param name="cancellationToken">Cancels the turn before its commit begins.</param>
    /// <returns>The terminal outcome after transaction and scope cleanup.</returns>
    public async Task<ProjectionTurnResult> ProjectNextAsync(
        ProjectionGeneration generation,
        IProjection<TContext> projection,
        FeedLimits limits,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(limits);

        var ending = await ExecuteAsync(
            async (database, transaction, token) =>
            {
                var result = await feed.ProjectNextAsync(
                    transaction.GetDbTransaction(),
                    generation,
                    new Saving(database, transaction, projection),
                    limits,
                    token
                );
                return (result, result.Status == ProjectionTurnStatus.Applied);
            },
            cancellationToken
        );
        return ending.Result is { } completed
            ? completed with
            {
                Error = ending.Error,
            }
            : new(
                ending.Kind switch
                {
                    Failure.Indeterminate => ProjectionTurnStatus.Indeterminate,
                    Failure.Cancelled => ProjectionTurnStatus.Cancelled,
                    _ => ProjectionTurnStatus.Failed,
                },
                Error: ending.Error
            );
    }

    /// <summary>Fences source writers and changes the active pointer only when the candidate is
    /// caught up and the pointer names the expected generation, in one owned transaction.</summary>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The candidate generation.</param>
    /// <param name="expectedActiveGeneration">The generation the pointer must name now, or null
    /// when it must name none.</param>
    /// <param name="cancellationToken">Cancels the activation before its commit begins.</param>
    /// <returns>The terminal outcome after transaction and scope cleanup.</returns>
    public async Task<ActivationResult> ActivateAsync(
        string name,
        string generation,
        string? expectedActiveGeneration,
        CancellationToken cancellationToken = default
    )
    {
        var ending = await ExecuteAsync(
            async (_, transaction, token) =>
            {
                var result = await feed.ActivateAsync(
                    transaction.GetDbTransaction(),
                    name,
                    generation,
                    expectedActiveGeneration,
                    token
                );
                return (result, result.Status == ActivationStatus.Activated);
            },
            cancellationToken
        );
        return ending.Result is { } completed
            ? completed with
            {
                Error = ending.Error,
            }
            : new(
                ending.Kind switch
                {
                    Failure.Indeterminate => ActivationStatus.Indeterminate,
                    Failure.Cancelled => ActivationStatus.Cancelled,
                    _ => ActivationStatus.Failed,
                },
                ending.Error
            );
    }

    private enum Failure
    {
        Failed = 1,
        Cancelled = 2,
        Indeterminate = 3,
    }

    // A completed result with any cleanup failure, or a failure combined with any cleanup
    // failure.
    private sealed record Ending<TResult>(TResult? Result, Failure Kind, Exception? Error)
        where TResult : class;

    private async Task<Ending<TResult>> ExecuteAsync<TResult>(
        Func<
            TContext,
            IDbContextTransaction,
            CancellationToken,
            Task<(TResult Result, bool Commit)>
        > action,
        CancellationToken token
    )
        where TResult : class
    {
        AsyncServiceScope? scope = null;
        IDbContextTransaction? transaction = null;
        TResult? result = null;
        Failure kind = Failure.Failed;
        Exception? error = null;
        bool committing = false;
        try
        {
            if (Transaction.Current is not null)
                throw new InvalidOperationException(
                    "Feed operations own native transactions; ambient transactions are unsupported."
                );

            token.ThrowIfCancellationRequested();
            scope = scopes.CreateAsyncScope();
            var database = scope.Value.ServiceProvider.GetRequiredService<TContext>();
            RequireFresh(database);
            transaction = await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                token
            );
            (var completed, bool commit) = await action(database, transaction, token);
            RequireTransaction(database, transaction);
            if (commit)
            {
                token.ThrowIfCancellationRequested();
                committing = true;
                await transaction.CommitAsync(token);
            }

            result = completed;
        }
        catch (Exception failure)
        {
            kind =
                committing ? Failure.Indeterminate
                : failure is OperationCanceledException && token.IsCancellationRequested
                    ? Failure.Cancelled
                : Failure.Failed;
            error = failure;
        }

        // Each resource gets its disposal attempt; cleanup never erases an acknowledged commit.
        error = await DisposeAsync(transaction, error);
        if (scope is { } created)
            error = await DisposeAsync(created, error);

        return new(result, kind, error);
    }

    private static async Task<Exception?> DisposeAsync(IAsyncDisposable? resource, Exception? prior)
    {
        try
        {
            if (resource is not null)
                await resource.DisposeAsync();

            return prior;
        }
        catch (Exception error)
        {
            return prior is null ? error : new AggregateException(prior, error);
        }
    }

    private static void RequireFresh(TContext database)
    {
        if (
            database.Database.GetDbConnection().State != System.Data.ConnectionState.Closed
            || database.Database.CurrentTransaction is not null
            || database.Database.GetEnlistedTransaction() is not null
            || database.ChangeTracker.Entries().Any()
        )
            throw new InvalidOperationException("Feed operations require a fresh native context.");
    }

    // The shared check also rejects a native transaction the reducer ended underneath EF's
    // wrapper, which stays current, before its connection is read.
    private static void RequireTransaction(TContext database, IDbContextTransaction transaction)
    {
        if (
            !ReferenceEquals(
                ParticipationTransactions.Current(database, ParticipationTransaction.Pinned),
                transaction
            )
            || transaction.GetDbTransaction().Connection != database.Database.GetDbConnection()
        )
            throw new InvalidOperationException(
                "The callback replaced or completed the owning transaction."
            );
    }

    // Runs the consumer's reducer on the turn's context, then saves what it staged.
    private sealed class Saving(
        TContext database,
        IDbContextTransaction transaction,
        IProjection<TContext> projection
    ) : IProjection
    {
        public async Task ApplyAsync(
            DbTransaction native,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            await projection.ApplyAsync(database, generation, page, cancellationToken);
            RequireTransaction(database, transaction);

            // The turn trusts the context's save, as the event store does. It refuses only a
            // save that returned with a staged insert or update still pending or detached, or a
            // staged deletion still pending, which would otherwise let the checkpoint pass events
            // whose output was never sent.
            (EntityEntry Entry, EntityState Saved)[] staged = database
                .ChangeTracker.Entries()
                .Where(entry =>
                    entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                )
                .Select(entry =>
                    (
                        entry,
                        entry.State == EntityState.Deleted
                            ? EntityState.Detached
                            : EntityState.Unchanged
                    )
                )
                .ToArray();
            await database.SaveChangesAsync(cancellationToken);
            RequireTransaction(database, transaction);
            if (staged.Any(item => item.Entry.State != item.Saved))
                throw new InvalidOperationException(
                    "The projection save left staged writes unsaved or detached."
                );
        }
    }
}
