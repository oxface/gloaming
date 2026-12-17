using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Microsoft.Extensions.Logging;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.Sqlite;

/// <summary>One-message SQLite dispatch from one outbox table. No transaction is held across
/// transport publication.</summary>
/// <remarks>
/// Each call claims one message with one <c>UPDATE … RETURNING</c> in a short transaction it begins with
/// ADO.NET on the caller's open connection, publishes it outside any transaction, then completes it or
/// records the failure in another short transaction. Every step is a write transaction on the one
/// database write lock, so dispatchers on one database serialize: run one per database. The caller
/// opens and closes the connection; the dispatcher never does. Construct it directly or register it
/// with
/// <see cref="SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed partial class SqliteOutboxDispatcher<TStore> : IOutboxDispatcher<TStore>
{
    // The longest delay CancellationTokenSource.CancelAfter accepts.
    private static readonly TimeSpan TimerLimit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly IMessagePublisher publisher;
    private readonly OutboxDispatchOptions options;
    private readonly string? routeKeys;
    private readonly string table;
    private readonly IOutboxFailurePolicy<TStore>? failurePolicy;
    private readonly ILogger? logger;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, default retry delay and optional route selection. The route
    /// keys are copied here.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentException">The route selection is empty or holds a blank key, or a key
    /// with an unpaired UTF-16 surrogate.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    public SqliteOutboxDispatcher(
        StorageTable table,
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(options);

        options = MessagingStorageRules.AdmitDispatchOptions(options);
        routeKeys = RouteKeys(options);
        this.table = SqliteSql.Quote(table);
        this.publisher = publisher;
        this.options = options;
        this.logger = logger;
        this.failurePolicy = failurePolicy;
    }

    // The admitted route selection as the claim's json_each argument, or null for every route.
    // Registration calls it too, so a key SQLite would change fails there rather than at the first
    // resolution.
    internal static string? RouteKeys(OutboxDispatchOptions options)
    {
        if (options.RouteKeys is not { } routes)
            return null;

        foreach (string route in routes)
            SqliteSql.RequireText(route, nameof(options));

        return JsonSerializer.Serialize(routes);
    }

    /// <inheritdoc />
    public async Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.State != ConnectionState.Open || Transaction.Current is not null)
            throw new InvalidOperationException(
                "Dispatch requires an open connection without an ambient transaction; the dispatcher begins its own transactions on it."
            );

        // The lease starts on the database clock during the claim, so a local clock started
        // before the claim never outlasts it.
        long claimStarted = Stopwatch.GetTimestamp();
        var retained = await ClaimAsync(connection, cancellationToken);
        if (retained is null)
            return OutboxDispatchResult.NoWork;

        Claim claim;
        try
        {
            claim = new(retained.Rebuild(), retained.Token);
        }
        catch (Exception rebuildFailure) when (rebuildFailure is JsonException or ArgumentException)
        {
            return await DeadLetterUnreadableAsync(connection, retained, rebuildFailure)
                ? OutboxDispatchResult.FailureRecorded
                : OutboxDispatchResult.ClaimLost;
        }

        using var attempt = MessagingInstrumentation.StartDispatch(claim.Message);
        using var deadline = PublicationDeadline(claimStarted, cancellationToken);
        try
        {
            Exception? publicationFailure = null;
            try
            {
                await publisher.PublishAsync(claim.Message, deadline.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Acceptance can be ambiguous. Retain the claim for expiry rather than rewriting it.
                throw;
            }
            catch (OperationCanceledException timeout) when (deadline.IsCancellationRequested)
            {
                publicationFailure = new TimeoutException(
                    "Publication did not finish within three quarters of the outbox lease.",
                    timeout
                );
            }
            catch (Exception failure)
            {
                publicationFailure = failure;
            }

            if (publicationFailure is not null)
            {
                bool recorded;
                try
                {
                    // The failure already happened; cancelling its record would only lose it.
                    recorded = await RecordFailureAsync(connection, claim, publicationFailure);
                }
                catch (Exception storageFailure)
                {
                    throw new OutboxFailureAccountingException(
                        claim.Message.MessageId,
                        publicationFailure,
                        storageFailure
                    );
                }

                attempt.Fail(publicationFailure);
                if (logger is not null)
                    AttemptFailed(logger, "dispatch", claim.Message.MessageId, publicationFailure);

                return recorded
                    ? OutboxDispatchResult.FailureRecorded
                    : OutboxDispatchResult.ClaimLost;
            }

            bool completed;
            try
            {
                // The publisher has accepted the message. Cancelling completion cannot undo
                // that; it would only make the outcome uncertain and force a redelivery.
                completed = await CompleteAsync(connection, claim);
            }
            catch (Exception completionFailure)
            {
                throw new OutboxCompletionException(claim.Message.MessageId, completionFailure);
            }

            attempt.Complete(
                completed ? MessagingCompletion.Published : MessagingCompletion.ClaimLost
            );
            return completed ? OutboxDispatchResult.Published : OutboxDispatchResult.ClaimLost;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            attempt.Cancel();
            throw;
        }
        catch (Exception failure)
        {
            attempt.Fail(failure);
            if (logger is not null)
                AttemptFailed(logger, "dispatch", claim.Message.MessageId, failure);

            throw;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Message {MessageId} {Operation} attempt failed."
    )]
    private static partial void AttemptFailed(
        ILogger logger,
        string operation,
        Guid messageId,
        Exception? failure
    );

    // Publication may use three quarters of the lease. The rest keeps the failure record inside
    // the lease that fences it, so a slow publisher is charged instead of republished forever.
    private CancellationTokenSource PublicationDeadline(
        long claimStarted,
        CancellationToken cancellationToken
    )
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var budget = options.LeaseDuration * 0.75 - Stopwatch.GetElapsedTime(claimStarted);
        if (budget <= TimeSpan.Zero)
            deadline.Cancel();
        else if (budget <= TimerLimit)
            deadline.CancelAfter(budget);

        return deadline;
    }

    // Microsoft.Data.Sqlite begins every transaction IMMEDIATE unless it is asked to defer, so each
    // step holds the database write lock from BEGIN, before it reads.
    private static Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).AsTask();

    private async Task<RetainedClaim?> ClaimAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await BeginAsync(connection, cancellationToken);
        // One writer at a time, so the oldest eligible row is free: no row lock or skip is needed.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET lease_token = @token, lease_until = {SqliteSql.Now} + @duration,
                attempts = attempts + 1, revision = revision + 1
            WHERE message_id = (
                SELECT message_id FROM {table}
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqliteSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})
                  {(
                routeKeys is null
                    ? ""
                    : "AND destination IN (SELECT value FROM json_each(@routeKeys))"
            )}
                ORDER BY available_at, queued_at, message_id
                LIMIT 1
            )
            RETURNING message_id, destination, message_name, schema_version, payload, tenant_key,
                      correlation_id, causation_id, trace_parent, trace_state
            """
        );
        Guid token = Guid.NewGuid();
        SqliteSql.Parameter(command, "token", token);
        SqliteSql.Parameter(command, "duration", options.LeaseDuration);
        if (routeKeys is not null)
            SqliteSql.Parameter(command, "routeKeys", routeKeys);

        RetainedClaim? claim = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
                claim = new(
                    token,
                    SqliteSql.Id(reader, 0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetString(4),
                    SqliteSql.Text(reader, 5),
                    SqliteSql.Text(reader, 6),
                    SqliteSql.Text(reader, 7),
                    SqliteSql.Text(reader, 8),
                    SqliteSql.Text(reader, 9)
                );
        }

        // Commit the lease before rebuilding the envelope. A retained row that current admission
        // rejects is then charged under its fence instead of rolling back at the queue head.
        await transaction.CommitAsync(cancellationToken);
        return claim;
    }

    private async Task<bool> DeadLetterUnreadableAsync(
        DbConnection connection,
        RetainedClaim claim,
        Exception rebuildFailure
    )
    {
        using var attempt = MessagingInstrumentation.StartDispatch(claim.MessageId);
        bool recorded;
        try
        {
            // No envelope exists for the consumer policy to classify, and the same retained
            // values fail again on every claim. Stop the row with a fixed technical code.
            recorded = await RecordFailureAsync(connection, claim.MessageId, claim.Token, (_, _) =>
                new OutboxFailureDecision.DeadLetter(MessagingFailureCodes.MaterializationFailed)
            );
        }
        catch (Exception storageFailure)
        {
            var failure = new OutboxFailureAccountingException(
                claim.MessageId,
                rebuildFailure,
                storageFailure
            );
            attempt.Fail(failure);
            if (logger is not null)
                AttemptFailed(logger, "dispatch", claim.MessageId, null);

            throw failure;
        }

        attempt.Fail(rebuildFailure);
        // Validation messages can describe retained values; log the identity only.
        if (logger is not null)
            AttemptFailed(logger, "dispatch", claim.MessageId, null);

        return recorded;
    }

    private async Task<bool> CompleteAsync(DbConnection connection, Claim claim)
    {
        await using var transaction = await BeginAsync(connection, CancellationToken.None);
        // The lease fence: the same token on an undispatched row whose lease has not expired.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET dispatched_at = {SqliteSql.Now}, lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
              AND dead_lettered_at IS NULL AND lease_until > {SqliteSql.Now}
            """
        );
        SqliteSql.Parameter(command, "id", claim.Message.MessageId);
        SqliteSql.Parameter(command, "token", claim.Token);
        int changed = await command.ExecuteNonQueryAsync(CancellationToken.None);
        // A missing commit response is ambiguous; never classify it as a publication failure.
        await transaction.CommitAsync(CancellationToken.None);
        return changed == 1;
    }

    private Task<bool> RecordFailureAsync(
        DbConnection connection,
        Claim claim,
        Exception publicationFailure
    ) =>
        RecordFailureAsync(
            connection,
            claim.Message.MessageId,
            claim.Token,
            (failureCount, failuresSinceRedrive) =>
                failurePolicy is null
                    ? new OutboxFailureDecision.RetryAfter(
                        options.RetryDelay,
                        MessagingFailureCodes.PublicationFailed
                    )
                    : failurePolicy.Decide(
                        new(claim.Message, publicationFailure, failureCount, failuresSinceRedrive)
                    )
        );

    private async Task<bool> RecordFailureAsync(
        DbConnection connection,
        Guid messageId,
        Guid token,
        Func<long, long, OutboxFailureDecision> decide
    )
    {
        await using var transaction = await BeginAsync(connection, CancellationToken.None);
        long failureCount;
        long failuresSinceRedrive;
        await using (
            var select = SqliteSql.Command(
                transaction,
                $"""
                SELECT failure_count, failures_since_redrive FROM {table}
                WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
                  AND dead_lettered_at IS NULL AND lease_until > {SqliteSql.Now}
                """
            )
        )
        {
            SqliteSql.Parameter(select, "id", messageId);
            SqliteSql.Parameter(select, "token", token);
            await using var reader = await select.ExecuteReaderAsync(CancellationToken.None);
            if (!await reader.ReadAsync(CancellationToken.None))
                return false;

            failureCount = checked(reader.GetInt64(0) + 1);
            failuresSinceRedrive = checked(reader.GetInt64(1) + 1);
        }

        var failure = MessagingFailureRules.Normalize(decide(failureCount, failuresSinceRedrive));

        // The policy ran on the host clock; recheck expiry at the write.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqliteSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN {SqliteSql.Now} ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE {SqliteSql.Now} + @delay END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
              AND dead_lettered_at IS NULL AND lease_until > {SqliteSql.Now}
            """
        );
        SqliteSql.Parameter(command, "id", messageId);
        SqliteSql.Parameter(command, "token", token);
        SqliteSql.FailureParameters(command, failure);
        int changed = await command.ExecuteNonQueryAsync(CancellationToken.None);
        // Do not issue compensating accounting after a missing commit response.
        await transaction.CommitAsync(CancellationToken.None);
        return changed == 1;
    }

    private sealed record Claim(OutgoingMessage Message, Guid Token);

    // Committed claim values; rebuilding repeats current envelope admission.
    private sealed record RetainedClaim(
        Guid Token,
        Guid MessageId,
        string RouteKey,
        string MessageName,
        int SchemaVersion,
        string Payload,
        string? TenantKey,
        string? CorrelationId,
        string? CausationId,
        string? TraceParent,
        string? TraceState
    )
    {
        internal OutgoingMessage Rebuild() =>
            RetainedEnvelope.Outgoing(
                MessageId,
                RouteKey,
                MessageName,
                SchemaVersion,
                Payload,
                TenantKey,
                CorrelationId,
                CausationId,
                TraceParent,
                TraceState
            );
    }
}
