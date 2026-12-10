using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>Stages finite occurrences, suppression and bounded locked outbox handoff in caller-owned native transactions.</summary>
/// <typeparam name="TContext">The context owning both occurrences and the outbox, together with selected business changes.</typeparam>
public sealed partial class PostgresDueIntents<TContext>
    where TContext : DbContext
{
    private readonly TContext database;
    private readonly DueIntentStorage storage;
    private readonly DueIntentScope scope;

    /// <summary>Validates the fixed PostgreSQL occurrence/outbox model without opening a connection.</summary>
    public PostgresDueIntents(TContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        this.database = database;
        storage = new(database);
        scope = DueIntentScope.For(database);
    }

    /// <summary>Stages one immutable occurrence; performs no I/O, save or commit. A retained key or delivery ID cannot be reused.</summary>
    /// <remarks>Payload objects require unique property names recursively; ambiguous JSON is rejected before native staging.</remarks>
    public void Stage(DueIntentKey key, DateTimeOffset dueAt, OutgoingMessage message)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(message);
            DueIntentStorage.RequireInstant(dueAt);
            PostgresJsonValues.RequireUniqueProperties(message.Payload);
            scope.RequireTransaction(database);
            RequireUntracked(key);

            var row = DueIntentRecord.Create(key, dueAt, message);
            database.Add(row);
            scope.Record(database, row, inserted: true);
        }
        catch
        {
            scope.Failed = true;
            throw;
        }
    }

    /// <summary>Locks one stored occurrence and stages Pending to Cancelled. Results are proposals until commit; released work cannot be recalled.</summary>
    /// <remarks>
    /// Use each complete key once per fresh operation context. A matching tracked occurrence, including an unsaved Stage, is rejected.
    /// Suppression never rebuilds the retained envelope. A payload the provider cannot read is cancelled by a native write in the same transaction.
    /// </remarks>
    public async Task<DueIntentSuppression> SuppressAsync(
        DueIntentKey key,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            ArgumentNullException.ThrowIfNull(key);
            cancellationToken.ThrowIfCancellationRequested();
            scope.RequireTransaction(database);
            RequireUntracked(key);

            DueIntentRecord[] rows;
            try
            {
                rows = await Locked(key).ToArrayAsync(cancellationToken);
            }
            catch (Exception error) when (DueIntentStorage.Unreadable(error))
            {
                return await SuppressUnreadableAsync(key, cancellationToken);
            }

            if (rows.Length == 0)
                return DueIntentSuppression.Missing;

            var row = rows[0];
            DueIntentStorage.ValidateLifecycle(row);
            if (row.State == DueIntentState.Released)
                return DueIntentSuppression.AlreadyReleased;

            if (row.State == DueIntentState.Cancelled)
                return DueIntentSuppression.AlreadyCancelled;

            row.Transition(DueIntentState.Cancelled);
            scope.Record(database, row, inserted: false);
            return DueIntentSuppression.Suppressed;
        }
        catch
        {
            scope.Failed = true;
            throw;
        }
    }

    private IQueryable<DueIntentRecord> Locked(DueIntentKey key) =>
        database
            .Set<DueIntentRecord>()
            .FromSql(
                FormattableStringFactory.Create(
                    $"SELECT * FROM {storage.Table} WHERE scope_key = {{0}} AND schedule_id = {{1}} AND occurrence_id = {{2}} FOR UPDATE",
                    key.ScopeKey,
                    key.ScheduleId,
                    key.OccurrenceId
                )
            );

    private async Task<DueIntentSuppression> SuppressUnreadableAsync(
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        // No tracked row can exist, so stage nothing. The projection keeps EF filters, and
        // the conditional native write commits or rolls back with the caller's transaction.
        var states = await Locked(key).Select(row => row.State).ToArrayAsync(cancellationToken);
        if (states.Length == 0)
            return DueIntentSuppression.Missing;

        switch (states[0])
        {
            case DueIntentState.Released:
                return DueIntentSuppression.AlreadyReleased;
            case DueIntentState.Cancelled:
                return DueIntentSuppression.AlreadyCancelled;
            case DueIntentState.Pending:
                break;
            default:
                throw new InvalidDataException("The retained occurrence state is invalid.");
        }

        int changed = await database.Database.ExecuteSqlAsync(
            FormattableStringFactory.Create(
                $"UPDATE {storage.Table} SET state = {{3}} WHERE scope_key = {{0}} AND schedule_id = {{1}} AND occurrence_id = {{2}} AND state = {{4}}",
                key.ScopeKey,
                key.ScheduleId,
                key.OccurrenceId,
                (int)DueIntentState.Cancelled,
                (int)DueIntentState.Pending
            ),
            cancellationToken
        );
        if (changed != 1)
            throw new InvalidOperationException(
                "The locked pending occurrence left its lifecycle before suppression."
            );

        scope.RecordNativeCancellation(key);
        return DueIntentSuppression.Suppressed;
    }

    /// <summary>Locks eligible occurrences and stages at most 1..100 original envelopes in the same outbox. The caller saves and commits both.</summary>
    /// <remarks>
    /// Cutoff is explicit UTC at microsecond precision. SKIP LOCKED gives no FIFO, fairness or empty-backlog guarantee. No publisher executes here.
    /// An occurrence whose retained key, time or envelope cannot be rebuilt stays Pending and does not count toward the maximum.
    /// Inspect at most 100 locked candidates per call. When none of those candidates can be released, InvalidDataException identifies the first.
    /// </remarks>
    public async Task<IReadOnlyList<Guid>> ReleaseAsync(
        string scopeKey,
        DateTimeOffset cutoff,
        int maximum,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(scopeKey.Length, 256);
            ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(maximum, 100);
            cancellationToken.ThrowIfCancellationRequested();
            DueIntentStorage.RequireInstant(cutoff);
            scope.RequireTransaction(database);
            if (
                scope.HasNativeCancellationIn(scopeKey)
                || database
                    .ChangeTracker.Entries<DueIntentRecord>()
                    .Any(entry => entry.Entity.ScopeKey == scopeKey)
            )
                throw new InvalidOperationException(
                    "Release each scope in a fresh context without tracked occurrences for that scope."
                );

            var outbox = new EfOutbox<TContext>(database);
            List<Guid> released = [];
            Candidate? cursor = null;
            Candidate? invalid = null;
            ILogger? logger = null;
            // Keep the caller's transaction bounded even if privileged writes corrupted many rows.
            int remaining = 100;
            while (released.Count < maximum && remaining > 0)
            {
                int limit = Math.Min(maximum - released.Count, remaining);
                var batch = await LockEligibleAsync(
                    scopeKey,
                    cutoff,
                    cursor,
                    limit,
                    cancellationToken
                );
                remaining -= batch.Count;
                foreach (var candidate in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (candidate.Row is not { } row || Rebuild(row) is not { } envelope)
                    {
                        invalid ??= candidate;
                        logger ??= database
                            .GetService<ILoggerFactory>()
                            .CreateLogger<PostgresDueIntents<TContext>>();
                        InvalidOccurrence(logger, candidate.ScheduleId, candidate.OccurrenceId);
                        continue;
                    }

                    outbox.Enqueue(envelope);
                    var outgoing = database
                        .ChangeTracker.Entries<OutboxMessageRecord>()
                        .Single(entry => entry.Entity.MessageId == row.MessageId)
                        .Entity;
                    row.Transition(DueIntentState.Released);
                    scope.Record(database, row, inserted: false, outgoing);
                    released.Add(row.MessageId);
                }

                // Released rows remain Pending in storage until save, so continue after the
                // last locked identity rather than selecting this batch again.
                if (batch.Count < limit)
                    break;

                cursor = batch[^1];
            }

            if (released.Count == 0 && invalid is not null)
                throw new InvalidDataException(
                    $"Occurrence {invalid.ScheduleId}/{invalid.OccurrenceId} in the selected scope cannot be released: its retained key, time or envelope is invalid. Suppress it by key or repair it."
                );

            return released;
        }
        catch
        {
            scope.Failed = true;
            throw;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Due occurrence {ScheduleId}/{OccurrenceId} could not be released; it remains pending."
    )]
    private static partial void InvalidOccurrence(
        ILogger logger,
        Guid scheduleId,
        Guid occurrenceId
    );

    private OutgoingMessage? Rebuild(DueIntentRecord row)
    {
        try
        {
            return DueIntentStorage.Rebuild(row);
        }
        catch (InvalidDataException)
        {
            // Leave the stored occurrence unchanged and keep the tracker free of it.
            database.Entry(row).State = EntityState.Detached;
            return null;
        }
    }

    private async Task<List<Candidate>> LockEligibleAsync(
        string scopeKey,
        DateTimeOffset cutoff,
        Candidate? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        string sql =
            $"SELECT * FROM {storage.Table} WHERE scope_key = {{0}} AND state = 1 AND due_at <= {{1}}"
            + (after is null ? "" : " AND (due_at, schedule_id, occurrence_id) > ({3}, {4}, {5})")
            + " ORDER BY due_at, schedule_id, occurrence_id LIMIT {2} FOR UPDATE SKIP LOCKED";
        object[] arguments = after is null
            ? [scopeKey, cutoff, limit]
            : [scopeKey, cutoff, limit, after.DueAt, after.ScheduleId, after.OccurrenceId];
        var keys = await database
            .Set<DueIntentRecord>()
            .FromSql(FormattableStringFactory.Create(sql, arguments))
            .Select(row => new
            {
                row.DueAt,
                row.ScheduleId,
                row.OccurrenceId,
                row.MessageId,
            })
            .ToArrayAsync(cancellationToken);
        if (keys.Length == 0)
            return [];

        // Select the locked identities once. Repeating the selection after a decode error
        // could lock a different batch if another writer commits under ReadCommitted.
        Guid[] messageIds = keys.Select(key => key.MessageId).ToArray();
        var locked = database
            .Set<DueIntentRecord>()
            .Where(row => row.ScopeKey == scopeKey && messageIds.Contains(row.MessageId));
        List<Candidate> candidates = new(keys.Length);
        try
        {
            var rows = await locked.ToDictionaryAsync(row => row.MessageId, cancellationToken);
            foreach (var key in keys)
                candidates.Add(
                    new(key.DueAt, key.ScheduleId, key.OccurrenceId, rows[key.MessageId])
                );
        }
        catch (Exception error) when (DueIntentStorage.Unreadable(error))
        {
            // Provider decoding can fail before a row reaches envelope validation. Isolate
            // that row by reading the already locked identities one at a time.
            foreach (var key in keys)
            {
                DueIntentRecord? row;
                try
                {
                    row = await locked.SingleAsync(
                        row => row.MessageId == key.MessageId,
                        cancellationToken
                    );
                }
                catch (Exception rowError) when (DueIntentStorage.Unreadable(rowError))
                {
                    row = null;
                }

                candidates.Add(new(key.DueAt, key.ScheduleId, key.OccurrenceId, row));
            }
        }

        // PostgreSQL uuid order matches Guid comparison, so this restores the SQL order.
        candidates.Sort(
            (left, right) =>
                left.DueAt != right.DueAt ? left.DueAt.CompareTo(right.DueAt)
                : left.ScheduleId != right.ScheduleId ? left.ScheduleId.CompareTo(right.ScheduleId)
                : left.OccurrenceId.CompareTo(right.OccurrenceId)
        );
        return candidates;
    }

    private sealed record Candidate(
        DateTimeOffset DueAt,
        Guid ScheduleId,
        Guid OccurrenceId,
        DueIntentRecord? Row
    );

    private void RequireUntracked(DueIntentKey key)
    {
        if (
            scope.HasNativeCancellation(key)
            || database
                .ChangeTracker.Entries<DueIntentRecord>()
                .Any(entry =>
                    entry.Entity.ScopeKey == key.ScopeKey
                    && entry.Entity.ScheduleId == key.ScheduleId
                    && entry.Entity.OccurrenceId == key.OccurrenceId
                )
        )
            throw new InvalidOperationException(
                "Use a fresh stored observation once per complete occurrence key."
            );
    }
}
