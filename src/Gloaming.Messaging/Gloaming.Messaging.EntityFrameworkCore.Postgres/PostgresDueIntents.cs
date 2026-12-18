using System.Runtime.CompilerServices;
using System.Text.Json;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>Stages finite occurrences, suppression and bounded locked outbox handoff in caller-owned native transactions.</summary>
/// <typeparam name="TContext">The context owning the occurrences, together with selected business changes; also the outbox's store key.</typeparam>
public sealed partial class PostgresDueIntents<TContext>
    where TContext : DbContext
{
    private readonly TContext database;
    private readonly IOutbox<TContext> outbox;
    private readonly DueIntentStorage storage;
    private readonly DueIntentScope scope;

    /// <summary>Validates the fixed PostgreSQL occurrence model without opening a connection.</summary>
    /// <param name="database">The context that maps the occurrences.</param>
    /// <param name="outbox">The module's outbox, which release enqueues into on the context's
    /// transaction, such as a <c>PostgresOutbox</c> on the same database.</param>
    public PostgresDueIntents(TContext database, IOutbox<TContext> outbox)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(outbox);

        this.database = database;
        this.outbox = outbox;
        storage = new(database);
        scope = DueIntentScope.For(database);
    }

    /// <summary>Stages one immutable occurrence; performs no I/O, save or commit. A retained key or delivery ID cannot be reused.</summary>
    /// <remarks>Envelope admission already rejects payload objects that repeat a property name, which JSONB would collapse to the last one. Staging refuses a payload longer than <see cref="JsonAdmission.DefaultMaximumBytes"/> bytes of JSON text with <see cref="System.Text.Json.JsonException"/>. Release enqueues the payload as PostgreSQL renders it without the whitespace that rendering adds; numbers written with an exponent render in positional form, at most 32 characters longer each. The outbox measures that text against its own budget, and an occurrence whose payload it refuses stays Pending, like one that cannot be rebuilt.</remarks>
    public void Stage(DueIntentKey key, DateTimeOffset dueAt, OutgoingMessage message)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(message);
            JsonAdmission.AdmitSize(
                message.Payload,
                "message payload",
                JsonAdmission.DefaultMaximumBytes
            );
            DueIntentStorage.RequireInstant(dueAt);
            scope.RequireTransaction();
            RequireUntracked(key);

            var row = DueIntentRecord.Create(key, dueAt, message);
            database.Add(row);
            scope.Record(database, row, inserted: true);
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    /// <summary>Locks one stored occurrence and stages Pending to Cancelled. Results are proposals until commit; released work cannot be recalled.</summary>
    /// <remarks>
    /// Use each complete key once per fresh operation context. A matching tracked occurrence, including an unsaved Stage, is rejected.
    /// Suppression never rebuilds the retained envelope, so it also cancels an occurrence that release cannot rebuild.
    /// A found occurrence stays tracked whatever the result or the context's query tracking default, so a later release of its scope needs a fresh context.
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
            scope.RequireTransaction();
            RequireUntracked(key);

            var rows = await Locked(key).ToArrayAsync(cancellationToken);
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
            scope.Fail();
            throw;
        }
    }

    // Locked reads track their rows whatever the context's default: the transitions they stage,
    // and the same-context refusals, depend on it.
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
            )
            .AsTracking();

    /// <summary>Locks eligible occurrences, inserts at most 1..100 original envelopes into the same outbox on the caller's transaction and stages their release. The caller saves and commits both.</summary>
    /// <remarks>
    /// Cutoff is explicit UTC at microsecond precision. SKIP LOCKED gives no FIFO, fairness or empty-backlog guarantee. No publisher executes here.
    /// The envelopes are inserted at once, before the save: commit only after the save succeeds, or the messages commit while their occurrences stay pending.
    /// An occurrence whose retained key, time or envelope cannot be rebuilt, or whose payload the outbox refuses as longer than its budget, stays Pending, is logged and does not count toward the maximum.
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
            scope.RequireTransaction();
            if (
                database
                    .ChangeTracker.Entries<DueIntentRecord>()
                    .Any(entry => entry.Entity.ScopeKey == scopeKey)
            )
                throw new InvalidOperationException(
                    "Release each scope in a fresh context without tracked occurrences for that scope."
                );

            var transaction = database.Database.CurrentTransaction!.GetDbTransaction();
            List<Guid> released = [];
            DueIntentRecord? cursor = null;
            DueIntentRecord? invalid = null;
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
                remaining -= batch.Length;
                foreach (var row in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Rebuild(row) is not { } envelope)
                    {
                        invalid ??= row;
                        logger ??= Logger();
                        InvalidOccurrence(logger, row.ScheduleId, row.OccurrenceId);
                        continue;
                    }

                    try
                    {
                        await outbox.EnqueueAsync(transaction, envelope, cancellationToken);
                    }
                    catch (JsonException)
                    {
                        // The outbox refused the payload's size before writing anything. Like an
                        // envelope that cannot be rebuilt, the occurrence stays Pending and the
                        // rest of its scope is released.
                        database.Entry(row).State = EntityState.Detached;
                        invalid ??= row;
                        logger ??= Logger();
                        OversizedOccurrence(logger, row.ScheduleId, row.OccurrenceId);
                        continue;
                    }

                    row.Transition(DueIntentState.Released);
                    scope.Record(database, row, inserted: false);
                    released.Add(row.MessageId);
                }

                // Released rows remain Pending in storage until save, so continue after the
                // last locked identity rather than selecting this batch again.
                if (batch.Length < limit)
                    break;

                cursor = batch[^1];
            }

            if (released.Count == 0 && invalid is not null)
                throw new InvalidDataException(
                    $"Occurrence {invalid.ScheduleId}/{invalid.OccurrenceId} in the selected scope cannot be released: its retained key, time or envelope is invalid, or the outbox refuses its payload's size. Suppress it by key, repair it or raise the outbox's payload budget."
                );

            return released;
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    private ILogger Logger() =>
        database.GetService<ILoggerFactory>().CreateLogger<PostgresDueIntents<TContext>>();

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Due occurrence {ScheduleId}/{OccurrenceId} could not be released; it remains pending."
    )]
    private static partial void InvalidOccurrence(
        ILogger logger,
        Guid scheduleId,
        Guid occurrenceId
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Due occurrence {ScheduleId}/{OccurrenceId} has a payload longer than the outbox's budget; it remains pending."
    )]
    private static partial void OversizedOccurrence(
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

    // Every column is read as stored text or a scalar, so the provider cannot fail on retained
    // payload content; envelope rules run later, in Rebuild.
    private Task<DueIntentRecord[]> LockEligibleAsync(
        string scopeKey,
        DateTimeOffset cutoff,
        DueIntentRecord? after,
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
        return database
            .Set<DueIntentRecord>()
            .FromSql(FormattableStringFactory.Create(sql, arguments))
            .AsTracking()
            .ToArrayAsync(cancellationToken);
    }

    private void RequireUntracked(DueIntentKey key)
    {
        if (
            database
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
