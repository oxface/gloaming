namespace Gloaming.Messaging;

/// <summary>The lease, retry delay and routes of one module's dispatcher.</summary>
public sealed record OutboxDispatchOptions
{
    /// <summary>How long a claim lasts.</summary>
    /// <remarks>A positive time of at most <see cref="MessagingStorageRules.MaxLeaseDuration"/>; 30
    /// seconds by default. The database's clock counts it. The dispatcher cancels the publisher's
    /// token after three quarters of it and records that publication as a failure, leaving the rest
    /// for the record. After expiry another dispatcher can publish. Keep the publisher's own deadline
    /// below the three quarters.</remarks>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The delay before a failed publication is eligible again.</summary>
    /// <remarks>Zero or more; 5 seconds by default. Applies only without an
    /// <see cref="IOutboxFailurePolicy{TStore}"/>.</remarks>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The routes whose messages the dispatcher claims.</summary>
    /// <remarks><see cref="OutboxRoutes.Every"/> by default. A selection never changes, so another
    /// one needs a new dispatcher. Dispatchers with overlapping selections compete under the lease.
    /// A selection authenticates no owner, tenant or publisher.</remarks>
    public OutboxRoutes Routes { get; init; } = new OutboxRoutes.Every();
}
