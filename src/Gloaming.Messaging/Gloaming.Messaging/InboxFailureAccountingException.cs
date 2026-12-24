namespace Gloaming.Messaging;

/// <summary>Processing failed and the step could not finish recording the failure.</summary>
/// <remarks>Roll back or dispose the caller's transaction. The step never commits it; a failure
/// of the caller's commit is a separate error, and a lost response does not establish rollback.</remarks>
public sealed class InboxFailureAccountingException : Exception
{
    /// <summary>Retains delivery identity and both original errors without including its envelope.</summary>
    /// <param name="subscriptionKey">The receiver's stable processing registration.</param>
    /// <param name="producerKey">The receiver-assigned producer namespace.</param>
    /// <param name="messageId">The retained delivery identity.</param>
    /// <param name="processingFailure">The original handler, completion or envelope rebuild error,
    /// which becomes the inner exception and can quote a fragment of a stored or received
    /// value.</param>
    /// <param name="accountingFailure">The error that stopped the failure's recording.</param>
    /// <param name="retainedEnvelopeUnreadable">Whether the original error came from rebuilding the
    /// retained envelope.</param>
    public InboxFailureAccountingException(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Exception processingFailure,
        Exception accountingFailure,
        bool retainedEnvelopeUnreadable = false
    )
        : base(
            "Inbox processing failed and failure accounting was not confirmed.",
            processingFailure
        )
    {
        SubscriptionKey = subscriptionKey;
        ProducerKey = producerKey;
        MessageId = messageId;
        ProcessingFailure = processingFailure;
        AccountingFailure = accountingFailure;
        RetainedEnvelopeUnreadable = retainedEnvelopeUnreadable;
    }

    /// <summary>The receiver's stable processing registration.</summary>
    public string SubscriptionKey { get; }

    /// <summary>The receiver-assigned producer namespace.</summary>
    public string ProducerKey { get; }

    /// <summary>The retained delivery identity.</summary>
    public Guid MessageId { get; }

    /// <summary>The original handler, save, completion or envelope rebuild error, also the inner
    /// exception.</summary>
    /// <remarks>It can quote a fragment of a stored or received value.
    /// <see cref="RetainedEnvelopeUnreadable"/> says when it is the rebuild error.</remarks>
    public Exception ProcessingFailure { get; }

    /// <summary>Whether <see cref="ProcessingFailure"/> came from rebuilding the retained
    /// envelope.</summary>
    /// <remarks>When true, the retained values no longer form an envelope, no handler ran and the
    /// error can quote a fragment of a stored value: log its type, not its text.</remarks>
    public bool RetainedEnvelopeUnreadable { get; }

    /// <summary>The rollback, policy or metadata-write error.</summary>
    public Exception AccountingFailure { get; }

    /// <summary>Describes this exception and both errors, so a log keeps the accounting error.</summary>
    /// <returns>The native description followed by <see cref="AccountingFailure"/>.</returns>
    public override string ToString() =>
        $"{base.ToString()}{Environment.NewLine}Accounting failure: {AccountingFailure}";
}
