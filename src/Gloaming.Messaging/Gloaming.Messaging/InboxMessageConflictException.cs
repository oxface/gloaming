namespace Gloaming.Messaging;

/// <summary>A delivery's identity was received again with other content.</summary>
public sealed class InboxMessageConflictException : InvalidOperationException
{
    /// <summary>Creates the exception for one conflicting delivery, without payload or tenant
    /// data.</summary>
    /// <param name="subscriptionKey">The subscription that received the delivery.</param>
    /// <param name="producerKey">The producer of the delivery.</param>
    /// <param name="messageId">The delivery's message ID.</param>
    public InboxMessageConflictException(string subscriptionKey, string producerKey, Guid messageId)
        : base("An inbox delivery identity was reused with incompatible content.")
    {
        SubscriptionKey = subscriptionKey;
        ProducerKey = producerKey;
        MessageId = messageId;
    }

    /// <summary>The subscription that received the delivery.</summary>
    public string SubscriptionKey { get; }

    /// <summary>The producer of the delivery.</summary>
    public string ProducerKey { get; }

    /// <summary>The conflicting delivery identity.</summary>
    public Guid MessageId { get; }
}
