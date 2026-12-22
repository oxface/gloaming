namespace Gloaming.Messaging;

/// <summary>Dispatch failed during envelope rebuild or publication and durable failure accounting was not confirmed.</summary>
/// <remarks>After a publisher error, transport acceptance may have occurred. Accounting commit may have occurred for either failure. Inspect fresh storage.</remarks>
public sealed class OutboxFailureAccountingException : Exception
{
    /// <summary>Preserves message identity and both errors without retaining the envelope.</summary>
    /// <param name="messageId">The retained outgoing identity.</param>
    /// <param name="publicationFailure">The original error, which becomes the inner exception.</param>
    /// <param name="accountingFailure">The error that stopped the failure's recording.</param>
    public OutboxFailureAccountingException(
        Guid messageId,
        Exception publicationFailure,
        Exception accountingFailure
    )
        : base(
            "Outbox dispatch failed and failure accounting was not confirmed.",
            publicationFailure
        )
    {
        MessageId = messageId;
        PublicationFailure = publicationFailure;
        AccountingFailure = accountingFailure;
    }

    /// <summary>The retained outgoing identity.</summary>
    public Guid MessageId { get; }

    /// <summary>The original envelope rebuild or publisher error, also the inner exception. A publisher error does not prove transport rejection.</summary>
    public Exception PublicationFailure { get; }

    /// <summary>The accounting lock, policy, SQL or commit error.</summary>
    public Exception AccountingFailure { get; }

    /// <summary>Describes this exception and both errors, so a log keeps the accounting error.</summary>
    /// <returns>The native description followed by <see cref="AccountingFailure"/>.</returns>
    public override string ToString() =>
        $"{base.ToString()}{Environment.NewLine}Accounting failure: {AccountingFailure}";
}
