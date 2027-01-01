using System.Data.Common;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Runs projection turns and activations over a committed feed, each in a scope, context
/// and transaction that it owns.</summary>
/// <remarks>
/// <para>It saves the reducer's EF output and commits it with the checkpoint. No worker or retry
/// loop is installed. When the context's execution strategy retries, each call runs inside it: the
/// strategy can repeat a turn or activation in another scope until its commit begins, and never
/// after.</para>
/// <para>The runner works with any database package's <see cref="EventFeed"/>. It begins a
/// ReadCommitted transaction through the context (SQLite runs every transaction serializable),
/// passes that transaction to the feed, and commits only an
/// <see cref="ProjectionTurnStatus.Applied"/> turn or an <see cref="ActivationStatus.Activated"/>
/// activation. A failure or cancellation is thrown once the transaction and scope are disposed, and
/// a commit that began without acknowledgment as <see cref="CommitNotConfirmedException"/>. A
/// cleanup failure never replaces the operation's own failure or an acknowledged commit, whose
/// result carries it; when nothing was committed and only cleanup failed, that failure is
/// thrown.</para>
/// </remarks>
/// <typeparam name="TContext">The context that the runner resolves from each fresh
/// scope.</typeparam>
public sealed class ProjectionRunner<TContext>
    where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopes;
    private readonly EventFeed _feed;

    /// <summary>Binds the scope factory and the feed that the runner uses.</summary>
    /// <param name="scopes">Creates the scope that each operation resolves its context from; the
    /// factory establishes any operation context that the context needs.</param>
    /// <param name="feed">The database package's feed.</param>
    public ProjectionRunner(IServiceScopeFactory scopes, EventFeed feed)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(feed);

        _scopes = scopes;
        _feed = feed;
    }

    /// <summary>Applies the next page of events to a generation and commits the output with the
    /// checkpoint.</summary>
    /// <remarks>
    /// <para>A turn with no events and unchanged progress commits nothing. The reducer writes
    /// generation-qualified rows in the turn's transaction, through the context (staged or saved)
    /// or through SQL on its connection; it must not end that transaction, append source events or
    /// perform external effects. The turn then saves what is still staged, under the context's own
    /// change-detection setting.</para>
    /// <para>A failed turn's scope is discarded. Only an execution strategy of the context repeats the
    /// turn, and then the reducer runs again, on another context.</para>
    /// </remarks>
    /// <param name="generation">The generation to advance.</param>
    /// <param name="projection">The reducer that writes a page's output.</param>
    /// <param name="limits">The page's event and byte limits.</param>
    /// <param name="cancellationToken">Cancels the turn before its commit begins.</param>
    /// <returns><see cref="ProjectionTurnStatus.Applied"/>,
    /// <see cref="ProjectionTurnStatus.NoWork"/> or <see cref="ProjectionTurnStatus.Busy"/>, after
    /// transaction and scope cleanup.</returns>
    /// <exception cref="OperationCanceledException">Cancellation stopped the turn before its commit
    /// began, or was requested before the feed ended a turn that commits nothing.</exception>
    /// <exception cref="CommitNotConfirmedException">The commit began and was not
    /// acknowledged.</exception>
    /// <exception cref="FeedEventTooLargeException">The first event after the checkpoint exceeds
    /// the byte limit.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the scope's
    /// context is not fresh, the reducer replaced or completed the transaction, the save left
    /// staged writes unsaved, or the feed refused the turn
    /// (<see cref="EventFeed.ProjectNextAsync"/>).</exception>
    /// <exception cref="InvalidDataException">The checkpoint's stored cursor, the installed feed's
    /// identity or a stored event can no longer be read; the inner exception can quote a fragment
    /// of it.</exception>
    /// <exception cref="RetryLimitExceededException">A transient failure outlasted the retries of the
    /// context's execution strategy; it is the inner exception.</exception>
    /// <exception cref="DbUpdateException">Saving the reducer's staged output failed.</exception>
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

        var outcome = await RunOwnedAsync<ProjectionTurnResult>(
            async (database, transaction, token) =>
            {
                var turn = await _feed.ProjectNextAsync(
                    transaction.GetDbTransaction(),
                    generation,
                    new Saving(database, transaction, projection),
                    limits,
                    token
                );
                return new(turn, turn.Status == ProjectionTurnStatus.Applied);
            },
            notConfirmed: failure => new(generation.Name, generation.Generation, failure),
            cancellationToken
        );
        return outcome.Result with { CleanupFailure = outcome.CleanupFailure };
    }

    /// <summary>Makes a caught-up candidate generation the active one, in a transaction that the
    /// runner owns.</summary>
    /// <remarks>It locks the feed head against source writers and changes the pointer only when the
    /// candidate is caught up and the pointer names the expected generation
    /// (<see cref="EventFeed.ActivateAsync"/>).</remarks>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The candidate generation.</param>
    /// <param name="expectedActiveGeneration">The generation the pointer must name now, or null
    /// when it must name none.</param>
    /// <param name="cancellationToken">Cancels the activation before its commit begins.</param>
    /// <returns>The activation outcome after transaction and scope cleanup.</returns>
    /// <exception cref="ArgumentException">A name or generation is blank, longer than 256
    /// characters or contains NUL.</exception>
    /// <exception cref="OperationCanceledException">Cancellation stopped the activation before its
    /// commit began, or was requested before the feed ended one that commits nothing.</exception>
    /// <exception cref="CommitNotConfirmedException">The commit began and was not
    /// acknowledged.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the scope's
    /// context is not fresh, or the feed refused the activation
    /// (<see cref="EventFeed.ActivateAsync"/>).</exception>
    /// <exception cref="InvalidDataException">The checkpoint's stored cursor or the installed
    /// feed's identity can no longer be read; the inner exception can quote a fragment of
    /// it.</exception>
    /// <exception cref="RetryLimitExceededException">A transient failure outlasted the retries of the
    /// context's execution strategy; it is the inner exception.</exception>
    public async Task<ActivationResult> ActivateAsync(
        string name,
        string generation,
        string? expectedActiveGeneration,
        CancellationToken cancellationToken = default
    )
    {
        var outcome = await RunOwnedAsync<ActivationResult>(
            async (_, transaction, token) =>
            {
                var activation = await _feed.ActivateAsync(
                    transaction.GetDbTransaction(),
                    name,
                    generation,
                    expectedActiveGeneration,
                    token
                );
                return new(activation, activation.Status == ActivationStatus.Activated);
            },
            notConfirmed: failure => new(name, generation, failure),
            cancellationToken
        );
        return outcome.Result with { CleanupFailure = outcome.CleanupFailure };
    }

    private Task<OwnedTransaction.Outcome<TResult>> RunOwnedAsync<TResult>(
        Func<
            TContext,
            IDbContextTransaction,
            CancellationToken,
            Task<OwnedTransaction.Outcome<TResult>>
        > operation,
        Func<Exception, CommitNotConfirmedException> notConfirmed,
        CancellationToken token
    ) =>
        OwnedTransaction.RunAsync<TContext, TResult>(
            _scopes,
            "Feed operations own their database transactions; ambient transactions are unsupported.",
            "Feed operations require a fresh context.",
            resolve: null,
            operation,
            notConfirmed,
            token
        );

    // Runs after the reducer and before the save: without a current transaction, EF would save the
    // staged output in a transaction of its own, apart from the checkpoint.
    private static void RequireTransaction(TContext database, IDbContextTransaction transaction)
    {
        if (!ReferenceEquals(CallerTransaction.FindOpen(database), transaction))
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
            await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);
            if (staged.Any(item => item.Entry.State != item.Saved))
                throw new InvalidOperationException(
                    "The projection save left staged writes unsaved or detached."
                );

            // The save is virtual, and an override can throw before it returns its task.
            async Task<int> SaveAsync() => await database.SaveChangesAsync(cancellationToken);
        }
    }
}
