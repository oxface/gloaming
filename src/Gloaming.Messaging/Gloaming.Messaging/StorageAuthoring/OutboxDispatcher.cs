using System.Data.Common;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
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
public abstract class OutboxDispatcher<TStore> : IOutboxDispatcher<TStore>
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
    public async Task<OutboxDispatchResult> DispatchAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        MessagingStorageRules.AdmitDispatchBatchSize(batchSize);
        RefuseAmbientTransaction();

        // The leases start on the database clock during the claim, so a local clock started
        // before the claim never outlasts them.
        long claimStarted = _timeProvider.GetTimestamp();
        Guid leaseToken = Guid.NewGuid();
        var claimed = await ClaimCommittedAsync(
            connection,
            leaseToken,
            batchSize,
            cancellationToken
        );
        if (claimed.Count == 0)
            return new(0, 0, 0);

        var outcomes = new DispatchOutcomes();
        // A call for one message has only the span of that message.
        using var activity =
            batchSize > 1 ? MessagingInstrumentation.StartDispatchBatch(claimed.Count) : null;
        using var expiry = PublicationExpiry(claimStarted);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            expiry.Token
        );

        // Each publication starts on this flow before the next one, so a publisher sees the calls in
        // claim order. None waits for an earlier one to finish.
        var publications = new List<Publication>(claimed.Count);
        foreach (var retained in claimed)
        {
            var publication = new Publication(retained);
            publication.Ended = PublishAsync(
                publication,
                outcomes,
                deadline.Token,
                cancellationToken
            );
            publications.Add(publication);
        }

        var allEnded = Task.WhenAll(publications.Select(publication => publication.Ended));
        await Task.WhenAny(
            allEnded,
            Task.Delay(Timeout.InfiniteTimeSpan, _timeProvider, deadline.Token)
        );

        // The deadline or cancellation can leave publications running. The dispatcher records the
        // outcomes it has before it waits for the remaining calls. No call may still run once this
        // method ends, because the caller can then dispose the publisher.
        var ended = publications.ToLookup(publication => publication.Ended.IsCompleted);
        await RecordAsync(connection, leaseToken, [.. ended[true]], batchSize, outcomes);
        await allEnded.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await RecordAsync(connection, leaseToken, [.. ended[false]], batchSize, outcomes);

        var confirmed = outcomes.Confirmed;
        OutboxOutcomeNotConfirmedException? unconfirmed = null;
        if (outcomes.CompletionFailures.Count > 0 || outcomes.AccountingFailures.Count > 0)
        {
            unconfirmed = new(confirmed, outcomes.CompletionFailures, outcomes.AccountingFailures);
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", unconfirmed.GetType().FullName);
        }

        // The span ends before the call does, because its listener can throw and would replace the
        // exception that names the unconfirmed messages.
        outcomes.Diagnostics.Run(() => activity?.Dispose());
        if (unconfirmed is not null)
            throw unconfirmed;

        // The first fault of the host's logger or listeners, now that every outcome is recorded: one
        // that kept a message from the publisher, or one while recording.
        outcomes.Diagnostics.ThrowFirstFault();

        await allEnded;

        // A claim whose publication was cancelled is left to expire: acceptance can be ambiguous.
        if (outcomes.Cancellation is { } cancellation)
            ExceptionDispatchInfo.Throw(cancellation);

        return confirmed;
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

    /// <summary>Claims up to <paramref name="batchSize"/> eligible messages on
    /// <paramref name="transaction"/>, without waiting for a row another claim holds.</summary>
    /// <remarks>
    /// A message is eligible when it is neither dispatched nor dead-lettered, is available, carries
    /// no live lease and is of a route that <see cref="Options"/> select. Take the first eligible
    /// messages in queue order, each once, and skip rows locked by another claim where the database
    /// allows concurrent writers. The claim writes to each row <paramref name="leaseToken"/>, a lease
    /// until the database clock plus <see cref="OutboxDispatchOptions.LeaseDuration"/>, and adds one
    /// to the attempts and the revision. The leases start during this call. The dispatcher commits
    /// the claim before it rebuilds any envelope.
    /// </remarks>
    /// <param name="transaction">The claim's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="leaseToken">The claim's fresh lease token, the fence for every outcome of
    /// it.</param>
    /// <param name="batchSize">The most messages to claim.</param>
    /// <param name="cancellationToken">The caller's token for database calls. If the caller has
    /// cancelled when this step returns, the dispatcher rolls back the claim.</param>
    /// <returns>The claimed rows' stored values in queue order, or an empty list if none were
    /// claimed. The dispatcher starts publication calls in this order.</returns>
    protected abstract Task<IReadOnlyList<RetainedOutgoing>> ClaimAsync(
        DbTransaction transaction,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the listed messages dispatched on <paramref name="transaction"/> and clears
    /// their leases where the row still carries <paramref name="leaseToken"/>.</summary>
    /// <remarks>
    /// <para>
    /// Also adds one to the revision of each such row, even after lease expiry, and leaves the other
    /// rows alone. Waits for a successor's uncommitted claim. The dispatcher passes no cancellation
    /// token and commits the changes. A missing ID counts as a lost claim. Throw if a statement fails
    /// so the dispatcher reports the whole group as unconfirmed.
    /// </para>
    /// <para>
    /// Where dispatchers can record concurrently, avoid deadlocks over rows they both claimed.
    /// Either neither this step nor <see cref="RecordFailureAsync"/> keeps a lock on a row that
    /// lost the token, or this step locks rows in the order of <see cref="Guid.CompareTo(Guid)"/>
    /// on their IDs, the order in which the dispatcher records failures.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The completion's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="messageIds">One or more distinct IDs of messages the publisher accepted.
    /// The dispatcher can pass a second group for the same token when publications finish after
    /// the first group is recorded.</param>
    /// <param name="leaseToken">The claim's lease token.</param>
    /// <returns>The IDs of the rows that changed.</returns>
    protected abstract Task<IReadOnlySet<Guid>> CompleteAsync(
        DbTransaction transaction,
        IReadOnlyList<Guid> messageIds,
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

    // Runs the claim in a transaction of its own and commits it.
    private async Task<IReadOnlyList<RetainedOutgoing>> ClaimCommittedAsync(
        DbConnection connection,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await DatabaseCancellation.AwaitAndTranslateAsync(
            BeginAsync(),
            cancellationToken
        );
        var claimed = await DatabaseCancellation.AwaitAndTranslateAsync(
            ClaimStepAsync(),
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

        async Task<IReadOnlyList<RetainedOutgoing>> ClaimStepAsync() =>
            await ClaimAsync(transaction, leaseToken, batchSize, cancellationToken);
    }

    // Each publisher runs on its own asynchronous flow with its attempt current. The attempt starts
    // before this method first waits, so faults are kept in the order of the calls.
    private async Task PublishAsync(
        Publication publication,
        DispatchOutcomes outcomes,
        CancellationToken deadline,
        CancellationToken cancellationToken
    )
    {
        // The caller can cancel while the dispatch still starts its publications.
        if (cancellationToken.IsCancellationRequested)
        {
            publication.Cancellation = new OperationCanceledException(cancellationToken);
            return;
        }

        try
        {
            publication.Message = publication.Retained.Rebuild();
        }
        catch (Exception rebuildFailure) when (rebuildFailure is JsonException or ArgumentException)
        {
            publication.Failure = rebuildFailure;
            publication.Attempt = MessagingInstrumentation.StartDispatch(
                publication.Retained.MessageId
            );
            // A listener can throw when the attempt starts. The failure is recorded all the same.
            outcomes.Diagnostics.Run(publication.Attempt.ThrowStartFault);
            return;
        }

        publication.Attempt = MessagingInstrumentation.StartDispatch(publication.Message);
        if (publication.Attempt.StartFault is { } fault)
        {
            // It keeps the message from the publisher. The claim expires.
            outcomes.Diagnostics.Run(publication.Attempt.ThrowStartFault);
            if (fault is OperationCanceledException && cancellationToken.IsCancellationRequested)
                publication.Attempt.Cancel();
            else
                publication.Attempt.Fail(fault);

            outcomes.End(publication);
            return;
        }

        try
        {
            publication.Failure = await PublishAsync(
                publication.Message,
                deadline,
                cancellationToken
            );
            publication.Accepted = publication.Failure is null;
        }
        catch (OperationCanceledException cancellation)
        {
            publication.Cancellation = cancellation;
        }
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
        // The caller's cancellation cancels the deadline's token too. One that comes after the
        // translation above must not turn a failure into a timeout.
        catch (Exception timeout)
            when (deadline.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested
                && CanReportCancellation(timeout)
            )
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

    // What DatabaseCancellation takes for the caller's cancellation: a driver can report a cancelled
    // statement as its own exception, and EF can wrap that one.
    private static bool CanReportCancellation(Exception failure)
    {
        if (failure is OperationCanceledException)
            return true;

        for (Exception? cause = failure; cause is not null; cause = cause.InnerException)
            if (cause is DbException)
                return true;

        return false;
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

    // Completions commit before failures and apart from them, so that a failure that cannot be
    // recorded does not undo them.
    private async Task RecordAsync(
        DbConnection connection,
        Guid leaseToken,
        IReadOnlyList<Publication> ended,
        int batchSize,
        DispatchOutcomes outcomes
    )
    {
        // The spans of the database driver belong to the span of the batch, or without one to that of
        // the only message.
        using var current =
            batchSize == 1 && ended is [{ Attempt: { } only }]
                ? only.Resume(outcomes.Diagnostics)
                : (MessagingAttempt.ResumedActivity?)null;

        List<Publication> accepted = [];
        List<Publication> failed = [];
        foreach (var publication in ended)
        {
            if (publication.Cancellation is { } cancellation)
            {
                outcomes.Cancellation ??= cancellation;
                publication.Attempt?.Cancel();
                outcomes.End(publication);
            }
            else if (publication.Failure is not null)
                failed.Add(publication);
            else if (publication.Accepted)
                accepted.Add(publication);
            // Otherwise a fault kept the message from the publisher. It has no outcome to record,
            // and its attempt has ended.
        }

        if (accepted.Count > 0)
            await CompleteAcceptedAsync(connection, leaseToken, accepted, outcomes);
        if (failed.Count > 0)
            await AccountFailedAsync(connection, leaseToken, failed, outcomes);
    }

    private async Task CompleteAcceptedAsync(
        DbConnection connection,
        Guid leaseToken,
        IReadOnlyList<Publication> accepted,
        DispatchOutcomes outcomes
    )
    {
        IReadOnlySet<Guid> completed;
        try
        {
            await using var transaction = await BeginTransactionAsync(
                connection,
                CancellationToken.None
            );
            completed = await CompleteAsync(
                transaction,
                [.. accepted.Select(publication => publication.Retained.MessageId)],
                leaseToken
            );
            // A missing commit response is ambiguous; never classify it as a publication failure.
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception completionFailure)
        {
            foreach (var publication in accepted)
            {
                var failure = new OutboxCompletionException(
                    publication.Retained.MessageId,
                    completionFailure
                );
                outcomes.CompletionFailures.Add(failure);
                publication.Attempt!.Fail(failure);
                outcomes.End(publication);
            }

            return;
        }

        foreach (var publication in accepted)
        {
            bool confirmed = completed.Contains(publication.Retained.MessageId);
            if (confirmed)
                outcomes.Published++;
            else
                outcomes.ClaimsLost++;

            publication.Attempt!.Complete(
                confirmed ? MessagingCompletion.Published : MessagingCompletion.ClaimLost
            );
            outcomes.End(publication);
        }
    }

    private async Task AccountFailedAsync(
        DbConnection connection,
        Guid leaseToken,
        IReadOnlyList<Publication> failed,
        DispatchOutcomes outcomes
    )
    {
        // The policy is the consumer's code: ask it before the transaction begins, for one message
        // after another. When it throws, only its message stays without an outcome.
        List<(Publication Publication, AccountedFailure Decision)> decided = [];
        foreach (var publication in failed)
        {
            try
            {
                using (publication.Attempt!.Resume(outcomes.Diagnostics))
                    decided.Add(
                        (
                            publication,
                            MessagingFailureRules.Normalize(
                                Decide(
                                    publication.Retained,
                                    publication.Message,
                                    publication.Failure!
                                )
                            )
                        )
                    );
            }
            catch (Exception policyFailure)
            {
                LeaveUnaccounted(publication, policyFailure, outcomes);
            }
        }

        if (decided.Count == 0)
            return;

        var recorded = new bool[decided.Count];
        try
        {
            await using var transaction = await BeginTransactionAsync(
                connection,
                CancellationToken.None
            );
            // In the order in which a completion of one statement locks its rows, so that the two
            // can't wait for each other.
            foreach (
                int index in Enumerable
                    .Range(0, recorded.Length)
                    .OrderBy(place => decided[place].Publication.Retained.MessageId)
            )
                recorded[index] = await RecordFailureAsync(
                    transaction,
                    decided[index].Publication.Retained.MessageId,
                    leaseToken,
                    decided[index].Decision
                );

            // Do not issue compensating accounting after a missing commit response.
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception storageFailure)
        {
            foreach (var (publication, _) in decided)
                LeaveUnaccounted(publication, storageFailure, outcomes);

            return;
        }

        for (int index = 0; index < recorded.Length; index++)
        {
            var publication = decided[index].Publication;
            bool confirmed = recorded[index];
            if (confirmed)
                outcomes.FailuresRecorded++;
            else
                outcomes.ClaimsLost++;

            publication.Attempt!.Fail(publication.Failure!);
            using (publication.Attempt.Resume(outcomes.Diagnostics))
                outcomes.Diagnostics.Run(() => LogFailure(publication, confirmed));

            outcomes.End(publication);
        }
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

    private void LogFailure(Publication publication, bool recorded)
    {
        if (publication.Message is null)
            AttemptLog.EnvelopeUnreadable(
                _logger,
                "dispatch",
                publication.Retained.MessageId,
                publication.Failure!.GetType().FullName,
                deadLettered: recorded
            );
        else
            AttemptLog.AttemptFailed(
                _logger,
                "dispatch",
                publication.Retained.MessageId,
                publication.Failure!
            );
    }

    private static void LeaveUnaccounted(
        Publication publication,
        Exception accountingFailure,
        DispatchOutcomes outcomes
    )
    {
        var failure = new OutboxFailureAccountingException(
            publication.Retained.MessageId,
            publication.Failure!,
            accountingFailure,
            retainedEnvelopeUnreadable: publication.Message is null
        );
        outcomes.AccountingFailures.Add(failure);
        publication.Attempt!.Fail(failure);
        outcomes.End(publication);
    }

    // One claimed message. A failure without a message means the envelope is unreadable.
    private sealed class Publication(RetainedOutgoing retained)
    {
        public RetainedOutgoing Retained { get; } = retained;
        public Task Ended { get; set; } = Task.CompletedTask;
        public OutgoingMessage? Message { get; set; }
        public MessagingAttempt? Attempt { get; set; }
        public bool Accepted { get; set; }
        public Exception? Failure { get; set; }
        public OperationCanceledException? Cancellation { get; set; }
    }

    private sealed class DispatchOutcomes
    {
        public int Published { get; set; }
        public int FailuresRecorded { get; set; }
        public int ClaimsLost { get; set; }
        public List<OutboxCompletionException> CompletionFailures { get; } = [];
        public List<OutboxFailureAccountingException> AccountingFailures { get; } = [];
        public OperationCanceledException? Cancellation { get; set; }
        public OutboxDispatchResult Confirmed => new(Published, FailuresRecorded, ClaimsLost);

        // Keeps a fault for the end of the dispatch, so that the outcomes of the other messages are
        // still recorded.
        public DiagnosticSteps Diagnostics { get; } = new();

        public void End(Publication publication) =>
            Diagnostics.Run(() => publication.Attempt?.Dispose());
    }
}
