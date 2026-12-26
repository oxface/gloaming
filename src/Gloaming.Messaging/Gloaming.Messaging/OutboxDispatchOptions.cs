namespace Gloaming.Messaging;

/// <summary>The lease, retry delay and route selection of one module's dispatcher.</summary>
public sealed record OutboxDispatchOptions
{
    /// <summary>How long a claim lasts, a positive time; 30 seconds by default.</summary>
    /// <remarks>The database's clock counts it. The dispatcher cancels the publisher's token after
    /// three quarters of it and records that publication as a failure, leaving the rest for the
    /// record. After expiry another dispatcher can publish. Keep the publisher's own deadline below
    /// the three quarters.</remarks>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The delay before a failed publication is eligible again, zero or more; 5 seconds by
    /// default.</summary>
    /// <remarks>Applies only without an <see cref="IOutboxFailurePolicy{TStore}"/>.</remarks>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The exact route keys whose messages the dispatcher claims; null, the default,
    /// claims all routes.</summary>
    /// <remarks>An empty collection is refused, because a list that came out empty by mistake must
    /// not claim every route. Blank and null entries are refused too. The dispatcher copies the
    /// keys when it is constructed, so a changed selection needs a new dispatcher. Dispatchers with
    /// overlapping selections compete under the lease. A selection authenticates no owner, tenant
    /// or publisher.</remarks>
    public IReadOnlyCollection<string>? RouteKeys { get; init; }
}
