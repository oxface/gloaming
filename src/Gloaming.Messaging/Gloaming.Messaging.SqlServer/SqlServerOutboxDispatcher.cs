using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Microsoft.Extensions.Logging;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.SqlServer;

/// <summary>One-message SQL Server dispatch from one outbox table. No transaction is held across
/// transport publication.</summary>
/// <remarks>
/// Each call claims one message in a short transaction it begins with ADO.NET on the caller's open
/// connection, publishes it outside any transaction, then completes it or records the failure in
/// another short transaction. The caller opens and closes the connection; the dispatcher never does.
/// Because the transactions begin with ADO.NET, EF transaction interceptors never run for them, even on
/// a connection an EF context opened. Construct it directly or register it with
/// <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed partial class SqlServerOutboxDispatcher<TStore> : IOutboxDispatcher<TStore>
{
    // The longest delay CancellationTokenSource.CancelAfter accepts.
    private static readonly TimeSpan TimerLimit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly IMessagePublisher publisher;
    private readonly OutboxDispatchOptions options;
    private readonly string[]? routeKeys;
    private readonly string table;
    private readonly IOutboxFailurePolicy<TStore>? failurePolicy;
    private readonly ILogger? logger;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, default retry delay and optional route selection. The route
    /// keys are copied here.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 128 characters, or the route
    /// selection is empty or holds a blank key or a key longer than 200 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    public SqlServerOutboxDispatcher(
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
        this.table = SqlServerSql.Quote(table);
        this.publisher = publisher;
        this.options = options;
        this.logger = logger;
        this.failurePolicy = failurePolicy;
    }

    // The admitted route selection, or null for every route. Registration calls it too, so a key
    // the table cannot hold fails there rather than at the first resolution.
    internal static string[]? RouteKeys(OutboxDispatchOptions options)
    {
        if (options.RouteKeys is not { } routes)
            return null;

        foreach (string route in routes)
            SqlServerSql.RequireKey(route, nameof(options));

        return [.. routes];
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

                // A durable outcome is known, so this is a result: the failure was recorded under
                // the claim's fence, or the claim was lost and the row is unchanged.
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

    private async Task<RetainedClaim?> ClaimAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        // UPDLOCK holds the selected row and READPAST skips rows other claims hold, in place of
        // FOR UPDATE SKIP LOCKED. The pending index has the ORDER BY's key order, so the scan
        // stops at the first row it can lock. With the keys reordered, workers stopped sharing the
        // backlog, most likely because a sort makes UPDLOCK hold every row read. The statement clock is one
        // instant, so eligibility and the new lease use the same time.
        await using var command = SqlServerSql.Command(transaction, "");
        Guid token = Guid.NewGuid();
        SqlServerSql.Parameter(command, "token", token);
        string leaseUntil = SqlServerSql.Later(
            command,
            "lease",
            SqlServerSql.Now,
            options.LeaseDuration
        );
        string routes = "";
        if (routeKeys is not null)
        {
            for (int index = 0; index < routeKeys.Length; index++)
                SqlServerSql.Parameter(command, "route" + index, routeKeys[index]);
            routes =
                "AND destination IN ("
                + string.Join(", ", routeKeys.Select((_, index) => "@route" + index))
                + ")";
        }

        command.CommandText = $"""
            WITH candidate AS (
                SELECT TOP (1) * FROM {table} WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now})
                  {routes}
                ORDER BY available_at, queued_at, message_id
            )
            UPDATE candidate
            SET lease_token = @token, lease_until = {leaseUntil},
                attempts = attempts + 1, revision = revision + 1
            OUTPUT inserted.message_id, inserted.destination, inserted.message_name, inserted.schema_version,
                   inserted.payload, inserted.tenant_key, inserted.correlation_id, inserted.causation_id,
                   inserted.trace_parent, inserted.trace_state;
            """;

        RetainedClaim? claim = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
                claim = new(
                    token,
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)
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
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            CancellationToken.None
        );
        // Establish the row lock before the final expiry predicate. A lock wait must not
        // allow a lease that expired while waiting to complete with an earlier clock value.
        await using (
            var locked = SqlServerSql.Command(
                transaction,
                $"""
                SELECT message_id FROM {table} WITH (UPDLOCK, ROWLOCK)
                WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
                  AND dead_lettered_at IS NULL AND lease_until > {SqlServerSql.Now}
                """
            )
        )
        {
            SqlServerSql.Parameter(locked, "id", claim.Message.MessageId);
            SqlServerSql.Parameter(locked, "token", claim.Token);
            if (await locked.ExecuteScalarAsync(CancellationToken.None) is null)
                return false;
        }

        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET dispatched_at = {SqlServerSql.Now}, lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
              AND dead_lettered_at IS NULL AND lease_until > {SqlServerSql.Now}
            """
        );
        SqlServerSql.Parameter(command, "id", claim.Message.MessageId);
        SqlServerSql.Parameter(command, "token", claim.Token);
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
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            CancellationToken.None
        );
        long failureCount;
        long failuresSinceRedrive;
        await using (
            var select = SqlServerSql.Command(
                transaction,
                $"""
                SELECT failure_count, failures_since_redrive FROM {table} WITH (UPDLOCK, ROWLOCK)
                WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
                  AND dead_lettered_at IS NULL AND lease_until > {SqlServerSql.Now}
                """
            )
        )
        {
            SqlServerSql.Parameter(select, "id", messageId);
            SqlServerSql.Parameter(select, "token", token);
            await using var reader = await select.ExecuteReaderAsync(CancellationToken.None);
            if (!await reader.ReadAsync(CancellationToken.None))
                return false;

            failureCount = checked(reader.GetInt64(0) + 1);
            failuresSinceRedrive = checked(reader.GetInt64(1) + 1);
        }

        var failure = MessagingFailureRules.Normalize(decide(failureCount, failuresSinceRedrive));

        // Locking the row does not renew its lease. Recheck expiry at the final write.
        await using var command = SqlServerSql.Command(transaction, "");
        string available = SqlServerSql.FailureParameters(command, failure);
        command.CommandText = $"""
            UPDATE {table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available},
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token AND dispatched_at IS NULL
              AND dead_lettered_at IS NULL AND lease_until > {SqlServerSql.Now}
            """;
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "token", token);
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
