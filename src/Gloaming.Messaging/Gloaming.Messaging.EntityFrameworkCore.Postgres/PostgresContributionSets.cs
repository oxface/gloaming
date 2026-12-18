using System.Runtime.CompilerServices;
using System.Text.Json;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>Retains named contributions and one technical completion/timeout notice in caller-owned native PostgreSQL transactions.</summary>
/// <typeparam name="TContext">The context owning contribution sets, finite signals and selected consumer changes; also the outbox's store key.</typeparam>
public sealed class PostgresContributionSets<TContext>
    where TContext : DbContext
{
    private readonly TContext database;
    private readonly IOutbox<TContext> outbox;
    private readonly ContributionStorage storage;
    private readonly ContributionScope scope;
    private readonly PostgresDueIntents<TContext> finite;

    /// <summary>Validates the provided contribution and finite model without opening a connection.</summary>
    /// <param name="database">The context that maps the contribution sets and occurrences.</param>
    /// <param name="outbox">The module's outbox, which outcome notices and released timeouts enqueue
    /// into on the context's transaction.</param>
    public PostgresContributionSets(TContext database, IOutbox<TContext> outbox)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(outbox);

        this.database = database;
        this.outbox = outbox;
        storage = new(database);
        scope = ContributionScope.For(database);
        finite = new(database, outbox);
    }

    /// <summary>Stages one immutable expected generation and optional finite timeout. Performs no I/O, save or commit.</summary>
    /// <remarks>Registering another generation does not change the consumer's current business relevance or deactivate another set. A completion, timeout signal or outcome payload longer than <see cref="JsonAdmission.DefaultMaximumBytes"/> bytes of JSON text throws <see cref="JsonException"/>. The completing addition and the timeout enqueue their notice as PostgreSQL renders it without the whitespace that rendering adds; numbers written with an exponent render in positional form, at most 32 characters longer each. An outbox that refuses that text as longer than its budget fails the call with <see cref="JsonException"/>.</remarks>
    public void Register(ContributionSetKey key, ContributionSetDefinition definition)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(definition);
            // The completion notice and timeout outcome are retained here and enqueued later, and
            // the timeout signal is staged as a due intent; all are checked before anything is
            // tracked.
            JsonAdmission.AdmitSize(
                definition.Completion.Payload,
                "message payload",
                JsonAdmission.DefaultMaximumBytes
            );
            if (definition.Timeout is { } expiry)
            {
                JsonAdmission.AdmitSize(
                    expiry.Signal.Payload,
                    "message payload",
                    JsonAdmission.DefaultMaximumBytes
                );
                JsonAdmission.AdmitSize(
                    expiry.Outcome.Payload,
                    "message payload",
                    JsonAdmission.DefaultMaximumBytes
                );
            }

            scope.RequireTransaction();
            Untracked(key);

            var row = ContributionSetRecord.Create(key, definition);
            database.Add(row);
            if (definition.Timeout is { } timeout)
                finite.Stage(key.TimerKey, timeout.DueAt, timeout.Signal);

            scope.Record(database, row, inserted: true);
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    /// <summary>Locks a generation and compares/stages one named contribution; the selected required count stages one original completion notice.</summary>
    /// <remarks>Each generation is used once per fresh operation context. Content equality uses its complete name/version/JSON values. No ambient deadline/admission/approval policy is evaluated. A value payload longer than <see cref="JsonAdmission.DefaultMaximumBytes"/> bytes of JSON text throws <see cref="JsonException"/> before any I/O. When this addition completes the set, an outbox that refuses the completion notice as longer than its budget fails the call with <see cref="JsonException"/>.</remarks>
    public async Task<ContributionResult> AddAsync(
        ContributionSetKey key,
        string contributorId,
        ContributionValue value,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            ContributionSetDefinition.Contributor(contributorId);
            ArgumentNullException.ThrowIfNull(value);
            JsonAdmission.AdmitSize(
                value.Payload,
                "contribution payload",
                JsonAdmission.DefaultMaximumBytes
            );

            var row = await LockAsync(key, cancellationToken);
            var definition = row.Definition();
            if (!definition.Expected.Contains(contributorId, StringComparer.Ordinal))
                throw new ArgumentException(
                    "The contributor identity is outside the retained explicit expected set.",
                    nameof(contributorId)
                );

            ContributionRecord[] received;
            try
            {
                received = await database
                    .Set<ContributionRecord>()
                    .AsNoTracking()
                    .Where(content =>
                        content.ScopeKey == key.ScopeKey
                        && content.WorkId == key.WorkId
                        && content.GenerationId == key.GenerationId
                    )
                    .Take(101)
                    .ToArrayAsync(cancellationToken);
            }
            catch (Exception error)
                when (error is JsonException || error.InnerException is JsonException)
            {
                // The provider decodes each retained payload before any value rule runs; a
                // payload it cannot read fails the whole query, with or without EF's
                // detailed-error wrapper.
                throw new InvalidDataException(ContributionRecord.Invalid, error);
            }

            if (
                received.Length > definition.Expected.Count
                || received.Any(content =>
                    !definition.Expected.Contains(content.ContributorId, StringComparer.Ordinal)
                )
                || (row.State == ContributionSetState.Completed)
                    != (received.Length >= definition.Required)
            )
                throw new InvalidDataException(
                    "Stored contributions do not match the retained expected set."
                );

            foreach (var content in received)
            {
                ContributionSetDefinition.Contributor(content.ContributorId);
                _ = content.Value();
            }

            var previous = received.SingleOrDefault(content =>
                content.ContributorId == contributorId
            );
            if (previous is not null)
            {
                if (!previous.Value().Same(value))
                    throw new ContributionConflictException();

                return ContributionResult.Duplicate;
            }

            if (row.State == ContributionSetState.Completed)
                return ContributionResult.AlreadyCompleted;

            if (row.State == ContributionSetState.TimedOut)
                return ContributionResult.AlreadyTimedOut;

            var added = ContributionRecord.Create(key, contributorId, value);
            database.Add(added);
            bool complete = received.Length + 1 == definition.Required;
            row.Advance(complete ? ContributionSetState.Completed : ContributionSetState.Open);
            if (complete)
            {
                await EnqueueAsync(definition.Completion, cancellationToken);
                if (definition.Timeout is not null)
                    await SuppressTimerAsync(key, cancellationToken);
            }

            scope.Record(database, row, inserted: false);
            scope.Record(database, added, inserted: true);
            return complete ? ContributionResult.Completed : ContributionResult.Accepted;
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    /// <summary>Locks a generation and stages timeout/outcome only when the explicit UTC observation is eligible and completion has not won.</summary>
    /// <remarks>A due finite signal does not itself close the set. Arrival/timeout order is the generation-lock winner, not a FIFO or strict business-deadline promise. An outbox that refuses the timeout outcome as longer than its budget fails the call with <see cref="JsonException"/>.</remarks>
    public async Task<ContributionTimeoutResult> TimeoutAsync(
        ContributionSetKey key,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            DueIntentStorage.RequireInstant(observedAt);

            var row = await LockAsync(key, cancellationToken);
            var definition = row.Definition();
            if (definition.Timeout is not { } timeout)
                throw new InvalidOperationException(
                    "This retained contribution set has no selected timeout."
                );

            if (row.State == ContributionSetState.Completed)
                return ContributionTimeoutResult.AlreadyCompleted;

            if (row.State == ContributionSetState.TimedOut)
                return ContributionTimeoutResult.AlreadyTimedOut;

            if (observedAt < timeout.DueAt)
                return ContributionTimeoutResult.NotDue;

            row.Advance(ContributionSetState.TimedOut);
            await EnqueueAsync(timeout.Outcome, cancellationToken);
            await SuppressTimerAsync(key, cancellationToken);
            scope.Record(database, row, inserted: false);
            return ContributionTimeoutResult.TimedOut;
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    private async Task SuppressTimerAsync(ContributionSetKey key, CancellationToken token)
    {
        if (await finite.SuppressAsync(key.TimerKey, token) == DueIntentSuppression.Missing)
            throw new InvalidDataException(
                "Retain the original finite timeout signal evidence for this contribution generation."
            );
    }

    // The outcome is inserted at once on the context's transaction, before the generation's save.
    private Task EnqueueAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
        outbox.EnqueueAsync(
            database.Database.CurrentTransaction!.GetDbTransaction(),
            message,
            cancellationToken
        );

    private async Task<ContributionSetRecord> LockAsync(
        ContributionSetKey key,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        token.ThrowIfCancellationRequested();
        scope.RequireTransaction();
        Untracked(key);

        string sql =
            $"SELECT * FROM {storage.SetsTable} WHERE scope_key = {{0}} AND work_id = {{1}} AND generation_id = {{2}} FOR UPDATE";
        // Track the locked row whatever the context's default: the transition staged on it
        // must reach the save.
        var rows = await database
            .Set<ContributionSetRecord>()
            .FromSql(
                FormattableStringFactory.Create(sql, key.ScopeKey, key.WorkId, key.GenerationId)
            )
            .AsTracking()
            .ToArrayAsync(token);
        if (rows.Length != 1)
            throw new InvalidOperationException(
                "The retained contribution generation does not exist."
            );

        return rows[0];
    }

    private void Untracked(ContributionSetKey key)
    {
        if (
            database
                .ChangeTracker.Entries<ContributionSetRecord>()
                .Any(entry =>
                    entry.Entity.ScopeKey == key.ScopeKey
                    && entry.Entity.WorkId == key.WorkId
                    && entry.Entity.GenerationId == key.GenerationId
                )
            || database
                .ChangeTracker.Entries<ContributionRecord>()
                .Any(entry =>
                    entry.Entity.ScopeKey == key.ScopeKey
                    && entry.Entity.WorkId == key.WorkId
                    && entry.Entity.GenerationId == key.GenerationId
                )
        )
            throw new InvalidOperationException(
                "Use a fresh stored observation once per complete contribution generation."
            );
    }
}
