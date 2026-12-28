using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;

namespace Gloaming.Messaging.StorageAuthoring;

// The batch: one claim, overlapping publications, then one transaction for the completions and one
// for the failures.
public abstract partial class OutboxDispatcher<TStore>
{
    /// <inheritdoc />
    public async Task<OutboxBatchResult> DispatchBatchAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        MessagingStorageRules.AdmitDispatchBatchSize(batchSize);
        RefuseAmbientTransaction();

        // As for one message, the local clock starts before the lease does.
        long claimStarted = _timeProvider.GetTimestamp();
        Guid leaseToken = Guid.NewGuid();
        var claimed = await ClaimCommittedAsync(
            connection,
            (transaction, token) => ClaimBatchAsync(transaction, leaseToken, batchSize, token),
            cancellationToken
        );
        if (claimed.Count == 0)
            return new(0, 0, 0);

        using var activity = MessagingInstrumentation.StartDispatchBatch(claimed.Count);
        using var expiry = PublicationExpiry(claimStarted);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            expiry.Token
        );

        // Each publication starts on this flow before the next one, so a publisher sees the calls in
        // claim order. None waits for an earlier one to finish.
        var outcomes = new BatchOutcomes();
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
        await RecordAsync(connection, leaseToken, [.. ended[true]], outcomes);
        await allEnded.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await RecordAsync(connection, leaseToken, [.. ended[false]], outcomes);

        var confirmed = outcomes.Confirmed;
        OutboxBatchNotConfirmedException? unconfirmed = null;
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
            throw new OperationCanceledException(
                "The caller cancelled the batch before every message had an outcome.",
                cancellation,
                cancellationToken
            );

        return confirmed;
    }

    /// <summary>Claims up to <paramref name="batchSize"/> eligible messages in queue order on
    /// <paramref name="transaction"/>, without waiting for a row another claim holds.</summary>
    /// <remarks>
    /// Each message is eligible, and is changed, as in <see cref="ClaimAsync"/>, and all carry
    /// <paramref name="leaseToken"/>. The base implementation repeats <see cref="ClaimAsync"/>
    /// until it returns no message, returns one that the batch already holds, or the batch is full.
    /// The dispatcher commits the claim before it rebuilds an envelope.
    /// </remarks>
    /// <param name="transaction">The claim's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="leaseToken">The batch's fresh lease token, the fence for every outcome in
    /// it.</param>
    /// <param name="batchSize">The most messages to claim.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The claimed rows' stored values in queue order, empty when no message is
    /// eligible.</returns>
    protected virtual async Task<IReadOnlyList<RetainedOutgoing>> ClaimBatchAsync(
        DbTransaction transaction,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        List<RetainedOutgoing> claimed = [];
        HashSet<Guid> held = [];
        // A row that comes back although the batch holds it has lost its lease to something outside
        // the batch. The claim ends there, so that the message is offered once.
        while (
            claimed.Count < batchSize
            && await ClaimAsync(transaction, leaseToken, cancellationToken) is { } next
            && held.Add(next.MessageId)
        )
            claimed.Add(next);

        return claimed;
    }

    /// <summary>Marks messages dispatched on <paramref name="transaction"/> and clears their lease,
    /// for each row that still carries <paramref name="leaseToken"/>.</summary>
    /// <remarks>Each row is changed as in <see cref="CompleteAsync"/>. The base implementation
    /// calls it for one message after another. Waits for a successor's uncommitted claim. The
    /// dispatcher commits.</remarks>
    /// <param name="transaction">The completion's transaction from
    /// <see cref="BeginTransactionAsync"/>.</param>
    /// <param name="messageIds">The messages of the batch that the publisher accepted.</param>
    /// <param name="leaseToken">The batch's lease token.</param>
    /// <returns>The IDs of the rows that changed; the rest no longer carried the token.</returns>
    protected virtual async Task<IReadOnlySet<Guid>> CompleteBatchAsync(
        DbTransaction transaction,
        IReadOnlyList<Guid> messageIds,
        Guid leaseToken
    )
    {
        HashSet<Guid> completed = [];
        foreach (var messageId in messageIds)
            if (await CompleteAsync(transaction, messageId, leaseToken))
                completed.Add(messageId);

        return completed;
    }

    // Each publisher runs on its own asynchronous flow with its attempt current. The attempt starts
    // before this method first waits, so the batch's faults are kept in the order of the calls.
    private async Task PublishAsync(
        Publication publication,
        BatchOutcomes outcomes,
        CancellationToken deadline,
        CancellationToken cancellationToken
    )
    {
        // The caller can cancel while the batch still starts its publications.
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

    // Completions commit before failures and apart from them, so that a failure that cannot be
    // recorded does not undo them.
    private async Task RecordAsync(
        DbConnection connection,
        Guid leaseToken,
        IReadOnlyList<Publication> ended,
        BatchOutcomes outcomes
    )
    {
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
        BatchOutcomes outcomes
    )
    {
        IReadOnlySet<Guid> completed;
        try
        {
            await using var transaction = await BeginTransactionAsync(
                connection,
                CancellationToken.None
            );
            completed = await CompleteBatchAsync(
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
        BatchOutcomes outcomes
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
        BatchOutcomes outcomes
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

    private sealed class BatchOutcomes
    {
        public int Published { get; set; }
        public int FailuresRecorded { get; set; }
        public int ClaimsLost { get; set; }
        public List<OutboxCompletionException> CompletionFailures { get; } = [];
        public List<OutboxFailureAccountingException> AccountingFailures { get; } = [];
        public OperationCanceledException? Cancellation { get; set; }
        public OutboxBatchResult Confirmed => new(Published, FailuresRecorded, ClaimsLost);

        // Keeps a fault for the end of the batch, so that the outcomes of the other messages are
        // still recorded.
        public DiagnosticSteps Diagnostics { get; } = new();

        public void End(Publication publication) =>
            Diagnostics.Run(() => publication.Attempt?.Dispose());
    }
}
