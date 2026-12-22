using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging;

/// <summary>One-message dispatch from one outbox table, with no transaction held across transport
/// publication. The dispatch sequence is the same on every database and lives here; each database
/// package derives a sealed dispatcher whose protected steps issue that database's statements.</summary>
/// <remarks>
/// <para>
/// Each call claims one message in a short transaction it begins with ADO.NET on the caller's open
/// connection, publishes it outside any transaction, then completes it or records the failure in
/// another short transaction. The caller opens and closes the connection; the dispatcher never
/// does. Because the transactions begin with ADO.NET, EF transaction interceptors never run for
/// them, even on a connection an EF context opened.
/// </para>
/// <para>
/// Gloaming's database packages derive this class; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public abstract partial class OutboxDispatcher<TStore> : IOutboxDispatcher<TStore>
{
    // The longest delay a CancellationTokenSource accepts.
    private static readonly TimeSpan TimerLimit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly IMessagePublisher publisher;
    private readonly IOutboxFailurePolicy<TStore>? failurePolicy;
    private readonly ILogger? logger;
    private readonly TimeProvider timeProvider;

    /// <summary>Called by a database package's dispatcher; see the class remarks.</summary>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, default retry delay and optional route selection. The route
    /// keys are copied here.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentException">The route selection is empty or holds a blank
    /// key.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    protected OutboxDispatcher(
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy,
        ILogger? logger,
        TimeProvider? timeProvider = null
    )
    {
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(options);

        Options = MessagingStorageRules.AdmitDispatchOptions(options);
        this.publisher = publisher;
        this.failurePolicy = failurePolicy;
        this.logger = logger;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The admitted options, with the route keys copied at construction.</summary>
    protected OutboxDispatchOptions Options { get; }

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
        Guid leaseToken = Guid.NewGuid();
        var retained = await ClaimNextAsync(connection, leaseToken, cancellationToken);
        if (retained is null)
            return OutboxDispatchResult.NoWork;

        OutgoingMessage message;
        try
        {
            message = retained.Rebuild();
        }
        catch (Exception rebuildFailure) when (rebuildFailure is JsonException or ArgumentException)
        {
            return await DeadLetterUnreadableAsync(
                connection,
                retained.MessageId,
                leaseToken,
                rebuildFailure
            )
                ? OutboxDispatchResult.FailureRecorded
                : OutboxDispatchResult.ClaimLost;
        }

        using var attempt = MessagingInstrumentation.StartDispatch(message);
        using var expiry = PublicationExpiry(claimStarted);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            expiry.Token
        );
        try
        {
            Exception? publicationFailure = null;
            try
            {
                await publisher.PublishAsync(message, deadline.Token);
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
                    recorded = await AccountAsync(
                        connection,
                        message.MessageId,
                        leaseToken,
                        message,
                        publicationFailure
                    );
                }
                catch (Exception storageFailure)
                {
                    throw new OutboxFailureAccountingException(
                        message.MessageId,
                        publicationFailure,
                        storageFailure
                    );
                }

                // A durable outcome is known, so this is a result: the failure was recorded under
                // the claim's fence, or the claim was lost and the row is unchanged.
                attempt.Fail(publicationFailure);
                if (logger is not null)
                    AttemptFailed(logger, "dispatch", message.MessageId, publicationFailure);

                return recorded
                    ? OutboxDispatchResult.FailureRecorded
                    : OutboxDispatchResult.ClaimLost;
            }

            bool completed;
            try
            {
                // The publisher has accepted the message. Cancelling completion cannot undo
                // that; it would only make the outcome uncertain and force a redelivery.
                completed = await CompleteClaimAsync(connection, message.MessageId, leaseToken);
            }
            catch (Exception completionFailure)
            {
                throw new OutboxCompletionException(message.MessageId, completionFailure);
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
                AttemptFailed(logger, "dispatch", message.MessageId, failure);

            throw;
        }
    }

    /// <summary>Begins one of the dispatcher's short transactions on
    /// <paramref name="connection"/>, at the isolation its statements need.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="cancellationToken">The caller's token for the claim, otherwise
    /// <see cref="CancellationToken.None"/>.</param>
    /// <returns>The begun transaction, which the dispatcher commits and disposes.</returns>
    protected abstract ValueTask<DbTransaction> BeginTransactionAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Claims the first eligible message in queue order on
    /// <paramref name="transaction"/>: one that is neither dispatched nor dead-lettered, is
    /// available, carries no live lease and matches <see cref="Options"/>' route selection, without
    /// waiting for a row another claim holds. The claim writes <paramref name="leaseToken"/>, a
    /// lease until the database clock plus <see cref="OutboxDispatchOptions.LeaseDuration"/>, and
    /// adds one to the attempts and the revision. The dispatcher commits the claim before it
    /// rebuilds the envelope.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The claim's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="leaseToken">The claim's fresh lease token, the fence for its outcome.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The claimed row's stored values, or null when no message is eligible.</returns>
    protected abstract Task<RetainedOutgoing?> ClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the message dispatched on <paramref name="transaction"/> and clears its
    /// lease, if the row still carries <paramref name="leaseToken"/>, waiting for a successor's
    /// uncommitted claim. The dispatcher commits.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The completion's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="messageId">The claimed message.</param>
    /// <param name="leaseToken">The claim's lease token.</param>
    /// <returns>True when the row changed; false when another claim had replaced the
    /// token.</returns>
    protected abstract Task<bool> CompleteAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    );

    /// <summary>Locks the row on <paramref name="transaction"/> if it still carries
    /// <paramref name="leaseToken"/>, so no successor can claim it before
    /// <see cref="RecordFailureAsync"/> writes, and reads its failure counts.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The accounting transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="messageId">The claimed message.</param>
    /// <param name="leaseToken">The claim's lease token.</param>
    /// <returns>The stored counts before this failure, or null when another claim had replaced the
    /// token.</returns>
    protected abstract Task<FailureCounts?> LockFailureCountsAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    );

    /// <summary>Records <paramref name="failure"/> on <paramref name="transaction"/>, under the
    /// lock <see cref="LockFailureCountsAsync"/> took and fenced by
    /// <paramref name="leaseToken"/>: adds one to both failure counts and the revision, retains
    /// the code and failure time, then dead-letters the row when the failure has no retry delay or
    /// makes it available after the delay, and clears the lease. The dispatcher commits.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The accounting transaction.</param>
    /// <param name="messageId">The claimed message.</param>
    /// <param name="leaseToken">The claim's lease token.</param>
    /// <param name="failure">The normalized decision.</param>
    /// <returns>True when the row changed.</returns>
    protected abstract Task<bool> RecordFailureAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken,
        AccountedFailure failure
    );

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

    // Publication may use three quarters of the lease. The rest leaves time to record the outcome
    // before the row can be claimed again, so a slow publisher is charged instead of republished.
    private CancellationTokenSource PublicationExpiry(long claimStarted)
    {
        var budget = Options.LeaseDuration * 0.75 - Stopwatch.GetElapsedTime(claimStarted);
        var delay =
            budget <= TimeSpan.Zero ? TimeSpan.Zero
            : budget <= TimerLimit ? budget
            : Timeout.InfiniteTimeSpan;

        return new CancellationTokenSource(delay, timeProvider);
    }

    private async Task<RetainedOutgoing?> ClaimNextAsync(
        DbConnection connection,
        Guid leaseToken,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await BeginTransactionAsync(connection, cancellationToken);
        var retained = await ClaimAsync(connection, transaction, leaseToken, cancellationToken);
        // Commit the lease before rebuilding the envelope. A retained row that current admission
        // rejects is then charged under its fence instead of rolling back at the queue head.
        await transaction.CommitAsync(cancellationToken);
        return retained;
    }

    private async Task<bool> DeadLetterUnreadableAsync(
        DbConnection connection,
        Guid messageId,
        Guid leaseToken,
        Exception rebuildFailure
    )
    {
        using var attempt = MessagingInstrumentation.StartDispatch(messageId);
        bool recorded;
        try
        {
            recorded = await AccountAsync(
                connection,
                messageId,
                leaseToken,
                message: null,
                rebuildFailure
            );
        }
        catch (Exception storageFailure)
        {
            var failure = new OutboxFailureAccountingException(
                messageId,
                rebuildFailure,
                storageFailure
            );
            attempt.Fail(failure);
            if (logger is not null)
                AttemptFailed(logger, "dispatch", messageId, null);

            throw failure;
        }

        attempt.Fail(rebuildFailure);
        // Validation messages can describe retained values; log the identity only.
        if (logger is not null)
            AttemptFailed(logger, "dispatch", messageId, null);

        return recorded;
    }

    private async Task<bool> CompleteClaimAsync(
        DbConnection connection,
        Guid messageId,
        Guid leaseToken
    )
    {
        await using var transaction = await BeginTransactionAsync(
            connection,
            CancellationToken.None
        );
        bool completed = await CompleteAsync(connection, transaction, messageId, leaseToken);
        // A missing commit response is ambiguous; never classify it as a publication failure.
        await transaction.CommitAsync(CancellationToken.None);
        return completed;
    }

    // Reads the counts under the row's lock, takes the decision and writes it in one transaction.
    // A null message is a retained row that no longer forms an envelope.
    private async Task<bool> AccountAsync(
        DbConnection connection,
        Guid messageId,
        Guid leaseToken,
        OutgoingMessage? message,
        Exception failure
    )
    {
        await using var transaction = await BeginTransactionAsync(
            connection,
            CancellationToken.None
        );
        if (
            await LockFailureCountsAsync(connection, transaction, messageId, leaseToken)
            is not { } stored
        )
            return false;

        var decision = Decide(
            message,
            failure,
            checked(stored.FailureCount + 1),
            checked(stored.FailuresSinceRedrive + 1)
        );
        bool recorded = await RecordFailureAsync(
            connection,
            transaction,
            messageId,
            leaseToken,
            MessagingFailureRules.Normalize(decision)
        );
        // Do not issue compensating accounting after a missing commit response.
        await transaction.CommitAsync(CancellationToken.None);
        return recorded;
    }

    private OutboxFailureDecision Decide(
        OutgoingMessage? message,
        Exception failure,
        long failureCount,
        long failuresSinceRedrive
    )
    {
        // No envelope exists for the consumer policy to classify, and the same retained values
        // fail again on every claim. Stop the row with a fixed technical code.
        if (message is null)
            return new OutboxFailureDecision.DeadLetter(
                MessagingFailureCodes.MaterializationFailed
            );

        return failurePolicy is null
            ? new OutboxFailureDecision.RetryAfter(
                Options.RetryDelay,
                MessagingFailureCodes.PublicationFailed
            )
            : failurePolicy.Decide(new(message, failure, failureCount, failuresSinceRedrive));
    }
}
