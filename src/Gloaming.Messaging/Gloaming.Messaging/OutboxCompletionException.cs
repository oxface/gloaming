namespace Gloaming.Messaging;

/// <summary>The publisher returned normally, but outbox completion was not confirmed.</summary>
/// <remarks>A dispatch reports it for each such message in
/// <see cref="OutboxOutcomeNotConfirmedException.CompletionFailures"/>. A missing commit response may
/// leave the message completed. Inspect fresh storage.</remarks>
public sealed class OutboxCompletionException : Exception
{
    /// <summary>Creates the exception with the message ID and the completion's failure, without the
    /// message itself.</summary>
    /// <param name="messageId">The message the publisher accepted.</param>
    /// <param name="completionFailure">The failure of the completion, kept as the inner
    /// exception.</param>
    public OutboxCompletionException(Guid messageId, Exception completionFailure)
        : base("Outbox completion was not confirmed after publication.", completionFailure)
    {
        MessageId = messageId;
    }

    /// <summary>The message whose completion was not confirmed.</summary>
    public Guid MessageId { get; }
}
