namespace Gloaming.Messaging;

/// <summary>Dispatch failed during envelope rebuild or publication and durable failure accounting was not confirmed.</summary>
/// <remarks>After a publisher error, transport acceptance may have occurred. Accounting commit may have occurred for either failure. Inspect fresh storage.</remarks>
public sealed class OutboxFailureAccountingException : Exception
{
    /// <summary>Preserves message identity and both errors without retaining the envelope.</summary>
    /// <param name="messageId">The retained outgoing identity.</param>
    /// <param name="publicationFailure">The original publisher or envelope rebuild error, which
    /// becomes the inner exception and can quote a fragment of a stored or published value.</param>
    /// <param name="accountingFailure">The error that stopped the failure's recording.</param>
    /// <param name="retainedEnvelopeUnreadable">Whether the original error came from rebuilding the
    /// retained envelope.</param>
    public OutboxFailureAccountingException(
        Guid messageId,
        Exception publicationFailure,
        Exception accountingFailure,
        bool retainedEnvelopeUnreadable = false
    )
        : base(
            "Outbox dispatch failed and failure accounting was not confirmed.",
            publicationFailure
        )
    {
        MessageId = messageId;
        PublicationFailure = publicationFailure;
        AccountingFailure = accountingFailure;
        RetainedEnvelopeUnreadable = retainedEnvelopeUnreadable;
    }

    /// <summary>The retained outgoing identity.</summary>
    public Guid MessageId { get; }

    /// <summary>The original envelope rebuild or publisher error, also the inner exception. A publisher error does not prove transport rejection.</summary>
    /// <remarks>It can quote a fragment of a stored or published value.
    /// <see cref="RetainedEnvelopeUnreadable"/> says when it is the rebuild error.</remarks>
    public Exception PublicationFailure { get; }

    /// <summary>Whether <see cref="PublicationFailure"/> came from rebuilding the retained
    /// envelope.</summary>
    /// <remarks>When true, the retained values no longer form an envelope, the publisher was not
    /// called and the error can quote a fragment of a stored value: log its type, not its
    /// text.</remarks>
    public bool RetainedEnvelopeUnreadable { get; }

    /// <summary>The policy, SQL or commit error.</summary>
    public Exception AccountingFailure { get; }

    /// <summary>Describes this exception and both errors, so a log keeps the accounting error.</summary>
    /// <returns>The native description followed by <see cref="AccountingFailure"/>.</returns>
    public override string ToString() =>
        $"{base.ToString()}{Environment.NewLine}Accounting failure: {AccountingFailure}";
}
