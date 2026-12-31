namespace Gloaming.Messaging;

/// <summary>Dispatch failed during envelope rebuild or publication and durable failure accounting was not confirmed.</summary>
/// <remarks>A dispatch reports it for each such message in
/// <see cref="OutboxOutcomeNotConfirmedException.AccountingFailures"/>. After a publisher error,
/// transport acceptance may have occurred. Accounting commit may have occurred for either failure.
/// Inspect fresh storage.</remarks>
public sealed class OutboxFailureAccountingException : Exception
{
    /// <summary>Keeps the message's identity and both errors without its envelope.</summary>
    /// <param name="messageId">The message's identity.</param>
    /// <param name="publicationFailure">The envelope rebuild error, or the publication's failure as
    /// <see cref="OutboxFailure.Exception"/> has it. It becomes the inner exception and can quote a
    /// fragment of a stored or published value.</param>
    /// <param name="accountingFailure">The error that stopped the failure's recording.</param>
    /// <param name="retainedEnvelopeUnreadable">Whether the original error came from rebuilding the
    /// stored envelope.</param>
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

    /// <summary>The message's identity.</summary>
    public Guid MessageId { get; }

    /// <summary>The envelope rebuild error, or the publication's failure as
    /// <see cref="OutboxFailure.Exception"/> has it, also the inner exception.</summary>
    /// <remarks>After the publication's deadline that can be a <see cref="TimeoutException"/> around the
    /// publisher's error. A publisher error does not prove that the transport rejected the message. The error
    /// can quote a fragment of a stored or published value.
    /// <see cref="RetainedEnvelopeUnreadable"/> says when it is the rebuild error.</remarks>
    public Exception PublicationFailure { get; }

    /// <summary>Whether <see cref="PublicationFailure"/> came from rebuilding the stored
    /// envelope.</summary>
    /// <remarks>When true, the stored values no longer form an envelope, the publisher was not
    /// called and the error can quote a fragment of a stored value: log its type, not its
    /// text.</remarks>
    public bool RetainedEnvelopeUnreadable { get; }

    /// <summary>The policy, SQL or commit error.</summary>
    public Exception AccountingFailure { get; }

    /// <summary>Describes this exception and both errors, so a log keeps the accounting error.</summary>
    /// <returns>The base description followed by <see cref="AccountingFailure"/>.</returns>
    public override string ToString() =>
        $"{base.ToString()}{Environment.NewLine}Accounting failure: {AccountingFailure}";
}
