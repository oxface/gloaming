using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>Claims messages from one outbox table, calls the publisher after the claim
/// commits and commits the outcomes.</summary>
/// <remarks>
/// <para>
/// Each call claims in a short transaction it begins with ADO.NET on the caller's open connection,
/// then publishes outside that transaction. Each recording step commits completions and
/// failures separately. The caller opens and closes the connection. Because the dispatcher
/// begins its transactions with ADO.NET, EF transaction interceptors never run for
/// them, even on a connection an EF context opened.
/// </para>
/// <para>
/// The dispatch sequence is the same on every database and lives here. Gloaming's database packages
/// derive this class with the statements of their database; it is not a supported extension point,
/// and its protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public abstract partial class OutboxDispatcher<TStore> : IOutboxDispatcher<TStore>
{
    private readonly IMessagePublisher _publisher;
    private readonly IOutboxFailurePolicy<TStore>? _failurePolicy;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>Called by a database package's dispatcher; see the class remarks.</summary>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, the default retry delay and the routes to claim.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failure returned as a result, while its activity is
    /// current, or null. A thrown failure is left to the caller to log.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or is longer than
    /// <see cref="MessagingStorageRules.MaxLeaseDuration"/>, or the retry delay is
    /// negative.</exception>
    protected OutboxDispatcher(
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy,
        ILogger? logger,
        TimeProvider? timeProvider
    )
    {
        ArgumentNullException.ThrowIfNull(publisher);

        MessagingStorageRules.AdmitDispatchOptions(options);

        Options = options;
        _publisher = publisher;
        _failurePolicy = failurePolicy;
        _logger = logger ?? NullLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The admitted options.</summary>
    protected OutboxDispatchOptions Options { get; }

    /// <inheritdoc />
    public async Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        RefuseAmbientTransaction();

        // The lease starts on the database clock during the claim, so a local clock started
        // before the claim never outlasts it.
        long claimStarted = _timeProvider.GetTimestamp();
        Guid leaseToken = Guid.NewGuid();
        var claimed = await ClaimCommittedAsync(
            connection,
            async (transaction, token) =>
                await ClaimAsync(transaction, leaseToken, token) is { } next ? [next] : [],
            cancellationToken
        );
        if (claimed is not [var retained])
            return OutboxDispatchResult.NoWork;

        OutgoingMessage message;
        try
        {
            message = retained.Rebuild();
        }
        catch (Exception rebuildFailure) when (rebuildFailure is JsonException or ArgumentException)
        {
            return await DeadLetterUnreadableAsync(connection, retained, leaseToken, rebuildFailure)
                ? OutboxDispatchResult.FailureRecorded
                : OutboxDispatchResult.ClaimLost;
        }

        using var expiry = PublicationExpiry(claimStarted);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            expiry.Token
        );
        var diagnostics = new DiagnosticSteps();
        bool thrown = false;
        var attempt = MessagingInstrumentation.StartDispatch(message);
        try
        {
            // A listener that threw keeps the message from the publisher. The claim expires.
            attempt.ThrowStartFault();

            var publicationFailure = await PublishAsync(message, deadline.Token, cancellationToken);
            if (publicationFailure is not null)
            {
                bool recorded;
                try
                {
                    // The failure already happened; cancelling its record would only lose it.
                    recorded = await AccountAsync(
                        connection,
                        retained,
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
                diagnostics.Run(() =>
                    AttemptLog.AttemptFailed(
                        _logger,
                        "dispatch",
                        message.MessageId,
                        publicationFailure
                    )
                );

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
            // Whoever catches a thrown failure logs it; the dispatcher logs only what it returns.
            thrown = true;
            attempt.Fail(failure);
            throw;
        }
        finally
        {
            diagnostics.Run(attempt.Dispose);
            // A fault replaces neither the exception that names an unconfirmed write nor the fault
            // of the start, which came before it.
            if (!thrown)
                diagnostics.ThrowFirstFault();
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
    /// <paramref name="transaction"/>, without waiting for a row another claim holds.</summary>
    /// <remarks>
    /// A message is eligible when it is neither dispatched nor dead-lettered, is available, carries
    /// no live lease and is of a route that <see cref="Options"/> select. The claim writes
    /// <paramref name="leaseToken"/>, a lease until the database clock plus
    /// <see cref="OutboxDispatchOptions.LeaseDuration"/>, and adds one to the attempts and the
    /// revision. The dispatcher commits the claim before it rebuilds the envelope.
    /// </remarks>
    /// <param name="transaction">The claim's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="leaseToken">The claim's fresh lease token, the fence for its outcome.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The claimed row's stored values, or null when no message is eligible.</returns>
    protected abstract Task<RetainedOutgoing?> ClaimAsync(
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the message dispatched on <paramref name="transaction"/> and clears its
    /// lease, if the row still carries <paramref name="leaseToken"/>.</summary>
    /// <remarks>Also adds one to the revision. Waits for a successor's uncommitted claim. The
    /// dispatcher commits.</remarks>
    /// <param name="transaction">The completion's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="messageId">The claimed message.</param>
    /// <param name="leaseToken">The claim's lease token.</param>
    /// <returns>True when the row changed; false when another claim had replaced the
    /// token.</returns>
    protected abstract Task<bool> CompleteAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    );

    /// <summary>Records <paramref name="failure"/> on <paramref name="transaction"/>, if the row
    /// still carries <paramref name="leaseToken"/>.</summary>
    /// <remarks>
    /// Waits for a successor's uncommitted claim. Adds one to both failure counts and the revision,
    /// stores the code and failure time, then dead-letters the row when the failure has no retry
    /// delay or makes it available after the delay, and clears the lease. The dispatcher commits.
    /// </remarks>
    /// <param name="transaction">The accounting transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="messageId">The claimed message.</param>
    /// <param name="leaseToken">The claim's lease token.</param>
    /// <param name="failure">The normalized decision.</param>
    /// <returns>True when the row changed; false when another claim had replaced the
    /// token.</returns>
    protected abstract Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken,
        AccountedFailure failure
    );

    private static void RefuseAmbientTransaction()
    {
        if (Transaction.Current is not null)
            throw new InvalidOperationException(
                "Dispatch requires a connection without an ambient transaction; the dispatcher begins its own transactions on it."
            );
    }

    // Returns the failure of the publication, or null when the publisher accepted the message. Throws
    // only the caller's cancellation.
    private async Task<Exception?> PublishAsync(
        OutgoingMessage message,
        CancellationToken deadline,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await DatabaseCancellation.AwaitAndTranslateAsync(
                PublishBeforeDeadlineAsync(),
                cancellationToken
            );

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Acceptance can be ambiguous. Leave the claim to expire rather than rewriting it.
            throw;
        }
        catch (OperationCanceledException timeout) when (deadline.IsCancellationRequested)
        {
            return new TimeoutException(
                "Publication did not finish within three quarters of the outbox lease.",
                timeout
            );
        }
        catch (Exception failure)
        {
            return failure;
        }

        // A publisher can throw before it returns its task.
        async Task PublishBeforeDeadlineAsync() => await _publisher.PublishAsync(message, deadline);
    }

    // Publication may use three quarters of the lease. The rest leaves time to record the outcome
    // before the row can be claimed again, so a slow publisher is charged instead of republished.
    // The admitted lease keeps the delay within what a timer takes.
    private CancellationTokenSource PublicationExpiry(long claimStarted)
    {
        var budget = Options.LeaseDuration * 0.75 - _timeProvider.GetElapsedTime(claimStarted);

        return new CancellationTokenSource(
            budget > TimeSpan.Zero ? budget : TimeSpan.Zero,
            _timeProvider
        );
    }

    // Runs the claim's statements in a transaction of their own and commits it, for one message and
    // for a batch.
    private async Task<IReadOnlyList<RetainedOutgoing>> ClaimCommittedAsync(
        DbConnection connection,
        Func<DbTransaction, CancellationToken, Task<IReadOnlyList<RetainedOutgoing>>> claim,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await DatabaseCancellation.AwaitAndTranslateAsync(
            BeginAsync(),
            cancellationToken
        );
        var claimed = await DatabaseCancellation.AwaitAndTranslateAsync(
            ClaimAsync(),
            cancellationToken
        );
        // Without a commit the claim rolls back, and the messages stay free for the next dispatcher.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Commit the lease before rebuilding an envelope. A stored row that current admission
            // rejects is then charged under its fence instead of rolling back at the queue head.
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception commitFailure)
        {
            throw new OutboxClaimNotConfirmedException(
                [.. claimed.Select(retained => retained.MessageId)],
                commitFailure
            );
        }

        // The commit didn't look at the token. A claim that nobody publishes expires with its lease.
        cancellationToken.ThrowIfCancellationRequested();

        return claimed;

        // A store can throw before it returns its task.
        async Task<DbTransaction> BeginAsync() =>
            await BeginTransactionAsync(connection, cancellationToken);

        async Task<IReadOnlyList<RetainedOutgoing>> ClaimAsync() =>
            await claim(transaction, cancellationToken);
    }

    private async Task<bool> DeadLetterUnreadableAsync(
        DbConnection connection,
        RetainedOutgoing retained,
        Guid leaseToken,
        Exception rebuildFailure
    )
    {
        var diagnostics = new DiagnosticSteps();
        var attempt = MessagingInstrumentation.StartDispatch(retained.MessageId);
        // A listener can throw when the attempt starts. The failure is recorded all the same.
        diagnostics.Run(attempt.ThrowStartFault);
        bool recorded;
        try
        {
            recorded = await AccountAsync(
                connection,
                retained,
                leaseToken,
                message: null,
                rebuildFailure
            );
        }
        catch (Exception storageFailure)
        {
            var failure = new OutboxFailureAccountingException(
                retained.MessageId,
                rebuildFailure,
                storageFailure,
                retainedEnvelopeUnreadable: true
            );
            attempt.Fail(failure);
            diagnostics.Run(attempt.Dispose);
            throw failure;
        }

        attempt.Fail(rebuildFailure);
        diagnostics.Run(() =>
            AttemptLog.EnvelopeUnreadable(
                _logger,
                "dispatch",
                retained.MessageId,
                rebuildFailure.GetType().FullName,
                deadLettered: recorded
            )
        );
        diagnostics.Run(attempt.Dispose);
        diagnostics.ThrowFirstFault();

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
        bool completed = await CompleteAsync(transaction, messageId, leaseToken);
        // A missing commit response is ambiguous; never classify it as a publication failure.
        await transaction.CommitAsync(CancellationToken.None);
        return completed;
    }

    // Takes the decision on the counts the claim returned, then writes it in one fenced
    // transaction. While the row carries the token nothing else changes them; once it doesn't, the
    // write changes no row and the decision is dropped. A null message is a stored row that no
    // longer forms an envelope.
    private async Task<bool> AccountAsync(
        DbConnection connection,
        RetainedOutgoing retained,
        Guid leaseToken,
        OutgoingMessage? message,
        Exception failure
    )
    {
        var decision = MessagingFailureRules.Normalize(Decide(retained, message, failure));
        await using var transaction = await BeginTransactionAsync(
            connection,
            CancellationToken.None
        );
        bool recorded = await RecordFailureAsync(
            transaction,
            retained.MessageId,
            leaseToken,
            decision
        );
        // Do not issue compensating accounting after a missing commit response.
        await transaction.CommitAsync(CancellationToken.None);
        return recorded;
    }

    private FailureDecision Decide(
        RetainedOutgoing retained,
        OutgoingMessage? message,
        Exception failure
    )
    {
        // No envelope exists for the consumer policy to classify, and the same stored values
        // fail again on every claim. Stop the row with a fixed technical code.
        if (message is null)
            return new FailureDecision.DeadLetter(MessagingFailureCodes.MaterializationFailed);

        return _failurePolicy is null
            ? new FailureDecision.RetryAfter(
                Options.RetryDelay,
                MessagingFailureCodes.PublicationFailed
            )
            : _failurePolicy.Decide(
                new(
                    message,
                    failure,
                    checked(retained.FailureCount + 1),
                    checked(retained.FailuresSinceRedrive + 1)
                )
            );
    }
}
