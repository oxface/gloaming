using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Rebuilds one aggregate's inline state and commits it, each attempt in its own scope and
/// transaction.</summary>
/// <remarks>Each attempt begins a ReadCommitted transaction. SQLite runs it serializable, and its
/// <c>BEGIN</c> can wait for another writer and fail before any load. The scope factory returns
/// scopes in which any operation context that the context needs, such as a tenant, is already
/// established. When the context's execution strategy retries, each attempt runs inside it, and the
/// strategy can repeat the attempt in another scope until its commit begins.</remarks>
/// <typeparam name="TAggregate">The aggregate, whose <see cref="IAggregateRebuilder{TAggregate}"/>
/// each scope provides.</typeparam>
/// <typeparam name="TContext">The context that the rebuilder saves through.</typeparam>
public sealed class AggregateRegenerator<TAggregate, TContext>
    where TAggregate : class
    where TContext : DbContext
{
    // The longest delay that a .NET timer accepts.
    private const uint MaxTimerDelayMilliseconds = uint.MaxValue - 1;

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _timeProvider;

    /// <summary>Binds the scope factory and the clock that the attempts use.</summary>
    /// <param name="scopes">Creates one scope for each attempt.</param>
    /// <param name="timeProvider">Times the delay between attempts; the system provider when
    /// null.</param>
    public AggregateRegenerator(IServiceScopeFactory scopes, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        _scopes = scopes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Rebuilds a stream's inline state and commits it, retrying a lost race up to
    /// <see cref="AggregateRegenerationOptions.MaxAttempts"/> attempts in total.</summary>
    /// <remarks>Any failure other than a lost race is thrown after the attempt's transaction and
    /// scope are disposed, unless the context's execution strategy repeats the attempt. The strategy
    /// never repeats a commit that was not acknowledged. A cleanup failure never replaces another one. When nothing was committed and
    /// only cleanup failed, that failure is thrown. An exception from the event decoding passes
    /// unchanged; with <c>JsonEventCodec</c> that is an <c>EventDecodingException</c>.</remarks>
    /// <param name="id">The stream to regenerate.</param>
    /// <param name="options">The attempt limit, retry delay and unique-violation rule.</param>
    /// <param name="cancellationToken">Cancels the operation before its commit begins.</param>
    /// <returns>The outcome, returned once the attempt's transaction and scope are
    /// disposed.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The ID is empty, or
    /// <see cref="AggregateRegenerationOptions.MaxAttempts"/> or
    /// <see cref="AggregateRegenerationOptions.RetryDelay"/> is outside its range.</exception>
    /// <exception cref="OperationCanceledException">Cancellation stopped the operation before its
    /// commit began, or was requested before a rebuild that commits nothing had ended.</exception>
    /// <exception cref="CommitNotConfirmedException">The commit began and was not
    /// acknowledged.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the scope's
    /// context is not fresh (it tracks an entity, has a transaction, or its connection is not
    /// closed), no rebuilder is registered, or the rebuild refused.</exception>
    /// <exception cref="InvalidDataException">The stored stream or state is not valid, or the
    /// rebuild refused what its history reader or <c>Rehydrate</c> returned.</exception>
    /// <exception cref="Gloaming.Events.History.EventHistoryException">The stream's events have a
    /// gap, a missing or extra version, or recorded times that go back.</exception>
    /// <exception cref="Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException">A transient
    /// failure outlasted the retries of the context's execution strategy; it is the inner
    /// exception.</exception>
    /// <exception cref="DbUpdateException">The rebuild's save failed for another reason than a lost
    /// race.</exception>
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
        if (retryDelay < TimeSpan.Zero || retryDelay.TotalMilliseconds > MaxTimerDelayMilliseconds)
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

            await Task.Delay(retryDelay, _timeProvider, cancellationToken);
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
            _scopes,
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
