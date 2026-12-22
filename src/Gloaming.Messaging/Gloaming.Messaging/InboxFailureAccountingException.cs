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
    /// <param name="processingFailure">The original error, which becomes the inner exception.</param>
    /// <param name="accountingFailure">The error that stopped the failure's recording.</param>
    public InboxFailureAccountingException(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Exception processingFailure,
        Exception accountingFailure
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
    }

    /// <summary>The receiver's stable processing registration.</summary>
    public string SubscriptionKey { get; }

    /// <summary>The receiver-assigned producer namespace.</summary>
    public string ProducerKey { get; }

    /// <summary>The retained delivery identity.</summary>
    public Guid MessageId { get; }

    /// <summary>The original handler, save or completion error, also the inner exception.</summary>
    public Exception ProcessingFailure { get; }

    /// <summary>The rollback, policy or metadata-write error.</summary>
    public Exception AccountingFailure { get; }

    /// <summary>Describes this exception and both errors, so a log keeps the accounting error.</summary>
    /// <returns>The native description followed by <see cref="AccountingFailure"/>.</returns>
    public override string ToString() =>
        $"{base.ToString()}{Environment.NewLine}Accounting failure: {AccountingFailure}";
}
