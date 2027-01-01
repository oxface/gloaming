namespace Gloaming.Messaging;

/// <summary>A lane whose processed receipts a worker deletes, and how long it keeps them.</summary>
/// <remarks>An <see cref="IInboxRetentionSource{TStore}"/> lists it. Creating one deletes nothing.
/// A delivery whose receipt is deleted is no longer recognized: when it arrives again, its handler
/// runs again. So keep receipts longer than a repeat can take to arrive.</remarks>
public sealed record InboxRetentionLane
{
    /// <summary>Names a lane and its retention period, without contacting a database.</summary>
    /// <param name="subscriptionKey">The exact subscription whose processed receipts are
    /// deleted.</param>
    /// <param name="producerKey">The exact producer whose processed receipts are deleted.</param>
    /// <param name="period">How long a row is kept after it was processed, greater than zero. To
    /// keep the rows for good, do not list the lane.</param>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses
    /// <paramref name="subscriptionKey"/> or <paramref name="producerKey"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="period"/> is zero or
    /// negative.</exception>
    public InboxRetentionLane(string subscriptionKey, string producerKey, TimeSpan period)
    {
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        MessagingStorageRules.AdmitRetentionPeriod(period, nameof(period));

        SubscriptionKey = subscriptionKey;
        ProducerKey = producerKey;
        Period = period;
    }

    /// <summary>The exact subscription whose processed receipts are deleted.</summary>
    public string SubscriptionKey { get; }

    /// <summary>The exact producer whose processed receipts are deleted.</summary>
    public string ProducerKey { get; }

    /// <summary>How long a row is kept after it was processed.</summary>
    public TimeSpan Period { get; }
}
