using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>
/// Executes one complete regeneration using fresh scopes and native transactions that request read committed.
/// SQLite runs them serializable, and its BEGIN can wait for another writer and fail before any load.
/// The supplied scope factory establishes any required authorized context before returning a scope.
/// </summary>
public sealed class AggregateRegenerator<TAggregate, TContext>
    where TAggregate : class
    where TContext : DbContext
{
    private readonly IServiceScopeFactory scopes;
    private readonly TimeProvider timeProvider;

    /// <summary>Uses native scope creation for independent regeneration attempts with consumer-established context.</summary>
    /// <param name="scopes">Creates one scope for each attempt.</param>
    /// <param name="timeProvider">Times the delay between attempts; the system provider when null.</param>
    public AggregateRegenerator(IServiceScopeFactory scopes, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        this.scopes = scopes;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Executes bounded fresh-scope replay/save/commit attempts and returns completion, absence or exhausted conflicts.</summary>
    /// <remarks>
    /// Any other failure is thrown as it occurred, after the attempt's transaction and scope are
    /// disposed; a cleanup failure never replaces it. When nothing was committed and only cleanup
    /// failed, that failure is thrown.
    /// </remarks>
    /// <param name="id">The stream to regenerate.</param>
    /// <param name="options">The attempt budget, retry delay and unique-violation rule.</param>
    /// <param name="cancellationToken">Cancels the operation before its commit begins.</param>
    /// <returns>The outcome after transaction and scope cleanup.</returns>
    /// <exception cref="OperationCanceledException">Cancellation stopped the operation before its
    /// commit began, or was requested before a rebuild that commits nothing had ended.</exception>
    /// <exception cref="CommitNotConfirmedException">The commit began and was not
    /// acknowledged.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, or the scope's
    /// context is not fresh: it tracks an entity, has a transaction, or its connection is not
    /// closed.</exception>
    /// <exception cref="InvalidDataException">The retained stream or state is corrupt.</exception>
    public async Task<AggregateRegenerationResult> RegenerateAsync(
        Guid id,
        AggregateRegenerationOptions options,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentNullException.ThrowIfNull(options);

        int maxAttempts = options.MaxAttempts;
        TimeSpan retryDelay = options.RetryDelay;

        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        if (retryDelay < TimeSpan.Zero || retryDelay.TotalMilliseconds > uint.MaxValue - 1L)
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Use a supported nonnegative delay."
            );

        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await AttemptAsync(
                id,
                attempt,
                options.UniqueViolations,
                cancellationToken
            );
            if (result.Status != AggregateRegenerationStatus.Conflict || attempt == maxAttempts)
                return result;

            await Task.Delay(retryDelay, timeProvider, cancellationToken);
        }
    }

    private async Task<AggregateRegenerationResult> AttemptAsync(
        Guid id,
        int attempt,
        IUniqueViolationClassifier? uniqueViolations,
        CancellationToken cancellationToken
    )
    {
        IAggregateRebuilder<TAggregate> rebuilder = null!;
        var outcome = await OwnedTransaction.RunAsync<TContext, AggregateRegenerationResult>(
            scopes,
            "Regeneration owns its transaction; ambient transactions are unsupported.",
            "Regeneration requires a fresh context that tracks nothing and has no transaction; use one whose connection is closed.",
            resolve: services =>
                rebuilder = services.GetRequiredService<IAggregateRebuilder<TAggregate>>(),
            async (database, _, token) =>
            {
                try
                {
                    var head = await rebuilder.RebuildAsync(id, token);
                    return head is null
                        ? new(
                            new(AggregateRegenerationStatus.NotFound, attempt, null, null),
                            Commit: false
                        )
                        : new(
                            new(AggregateRegenerationStatus.Completed, attempt, head, null),
                            Commit: true
                        );
                }
                catch (DbUpdateException failure)
                    when (LostRace(failure, database, uniqueViolations))
                {
                    return new(
                        new(AggregateRegenerationStatus.Conflict, attempt, null, null),
                        Commit: false
                    );
                }
            },
            notConfirmed: failure => new(id, failure),
            cancellationToken
        );

        return outcome.Result with
        {
            CleanupFailure = outcome.CleanupFailure,
        };
    }

    // The rebuild's own save lost to another writer of the stream.
    private static bool LostRace(
        DbUpdateException failure,
        TContext database,
        IUniqueViolationClassifier? uniqueViolations
    ) =>
        (
            uniqueViolations is null
                ? EventStreamConflicts.IsStreamConflict(failure)
                : EventStreamConflicts.IsStreamConflict(failure, uniqueViolations)
        ) && failure.Entries.All(entry => ReferenceEquals(entry.Context, database));
}
