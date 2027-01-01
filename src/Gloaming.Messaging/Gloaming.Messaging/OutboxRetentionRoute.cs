namespace Gloaming.Messaging;

/// <summary>A route whose dispatched messages a worker deletes, and how long it keeps
/// them.</summary>
/// <remarks>An <see cref="IOutboxRetentionSource{TStore}"/> lists it. Creating one deletes nothing.
/// A deleted message takes its ID with it, which a producer can then enqueue again.</remarks>
public sealed record OutboxRetentionRoute
{
    /// <summary>Names a route and its retention period, without contacting a database.</summary>
    /// <param name="routeKey">The exact route whose dispatched messages are deleted.</param>
    /// <param name="period">How long a row is kept after it was dispatched, greater than zero. To
    /// keep the rows for good, do not list the route.</param>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses
    /// <paramref name="routeKey"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="period"/> is zero or
    /// negative.</exception>
    public OutboxRetentionRoute(string routeKey, TimeSpan period)
    {
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        MessagingStorageRules.AdmitRetentionPeriod(period, nameof(period));

        RouteKey = routeKey;
        Period = period;
    }

    /// <summary>The exact route whose dispatched messages are deleted.</summary>
    public string RouteKey { get; }

    /// <summary>How long a row is kept after it was dispatched.</summary>
    public TimeSpan Period { get; }
}
