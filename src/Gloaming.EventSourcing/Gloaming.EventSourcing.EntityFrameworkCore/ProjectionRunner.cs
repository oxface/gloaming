using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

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
/// activation. A failure or cancellation is thrown as it occurred once the transaction and scope
/// are disposed, and a commit that began without acknowledgment as
/// <see cref="CommitNotConfirmedException"/>. A cleanup failure never replaces the operation's own
/// failure or an acknowledged commit, whose result carries it; when nothing was committed and
/// only cleanup failed, that failure is thrown.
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
    /// <returns><see cref="ProjectionTurnStatus.Applied"/>, <see cref="ProjectionTurnStatus.NoWork"/>
    /// or <see cref="ProjectionTurnStatus.Busy"/>, after transaction and scope cleanup.</returns>
    /// <exception cref="OperationCanceledException">Cancellation stopped the turn before its commit
    /// began, or was requested before the feed ended a turn that commits nothing.</exception>
    /// <exception cref="CommitNotConfirmedException">The commit began and was not
    /// acknowledged.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the scope's
    /// context is not fresh, the reducer replaced or completed the transaction, the save left
    /// staged writes unsaved, or the feed refused the turn
    /// (<see cref="EventFeed.ProjectNextAsync"/>).</exception>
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
                var turn = await feed.ProjectNextAsync(
                    transaction.GetDbTransaction(),
                    generation,
                    new Saving(database, transaction, projection),
                    limits,
                    token
                );
                return new(turn, turn.Status == ProjectionTurnStatus.Applied);
            },
            cancellationToken
        );
        return outcome.Result with { CleanupFailure = outcome.CleanupFailure };
    }

    /// <summary>Fences source writers and changes the active pointer only when the candidate is
    /// caught up and the pointer names the expected generation, in one owned transaction.</summary>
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
                var activation = await feed.ActivateAsync(
                    transaction.GetDbTransaction(),
                    name,
                    generation,
                    expectedActiveGeneration,
                    token
                );
                return new(activation, activation.Status == ActivationStatus.Activated);
            },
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
        CancellationToken token
    ) =>
        OwnedTransaction.RunAsync<TContext, TResult>(
            scopes,
            "Feed operations own native transactions; ambient transactions are unsupported.",
            "Feed operations require a fresh native context.",
            requireClosedConnection: true,
            resolve: null,
            operation,
            token
        );

    // Runs after the reducer and before the save: without a current transaction, EF would save the
    // staged output in a transaction of its own, apart from the checkpoint.
    private static void RequireTransaction(TContext database, IDbContextTransaction transaction)
    {
        if (
            !ReferenceEquals(database.Database.CurrentTransaction, transaction)
            || !IsActive(transaction.GetDbTransaction(), database.Database.GetDbConnection())
        )
            throw new InvalidOperationException(
                "The callback replaced or completed the owning transaction."
            );
    }

    // EF's wrapper stays current when the native transaction ends underneath it. Npgsql then keeps
    // the connection of a committed or rolled-back transaction but refuses its isolation level, as
    // SqlClient does; Microsoft.Data.Sqlite still reports the level but clears the connection.
    private static bool IsActive(DbTransaction native, DbConnection connection)
    {
        try
        {
            _ = native.IsolationLevel;
            return native.Connection == connection;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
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
            if (staged.Any(item => item.Entry.State != item.Saved))
                throw new InvalidOperationException(
                    "The projection save left staged writes unsaved or detached."
                );
        }
    }
}
