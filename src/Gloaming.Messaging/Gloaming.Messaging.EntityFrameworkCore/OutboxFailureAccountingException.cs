namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>Dispatch failed during envelope rebuild or publication and durable failure accounting was not confirmed.</summary>
/// <remarks>After a publisher error, transport acceptance may have occurred. Accounting commit may have occurred for either failure. Inspect fresh storage.</remarks>
public sealed class OutboxFailureAccountingException : AggregateException
{
    /// <summary>Preserves message identity and both errors without retaining the envelope.</summary>
    public OutboxFailureAccountingException(
        Guid messageId,
        Exception publicationFailure,
        Exception accountingFailure
    )
        : base(
            "Outbox dispatch failed and failure accounting was not confirmed.",
            publicationFailure,
            accountingFailure
        )
    {
        MessageId = messageId;
        PublicationFailure = publicationFailure;
        AccountingFailure = accountingFailure;
    }

    /// <summary>The retained outgoing identity.</summary>
    public Guid MessageId { get; }

    /// <summary>The original envelope rebuild or publisher error. A publisher error does not prove transport rejection.</summary>
    public Exception PublicationFailure { get; }

    /// <summary>The accounting lock, policy, SQL or commit error.</summary>
    public Exception AccountingFailure { get; }
}
