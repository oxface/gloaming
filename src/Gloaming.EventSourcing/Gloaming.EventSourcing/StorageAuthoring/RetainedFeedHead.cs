namespace Gloaming.EventSourcing.StorageAuthoring;

/// <summary>The stored feed head, as a database package's step returns it to
/// <see cref="EventFeed"/>.</summary>
/// <param name="Protocol">The installed feed protocol.</param>
/// <param name="FeedId">The installed feed identity.</param>
/// <param name="Position">The committed head position.</param>
public sealed record RetainedFeedHead(int Protocol, Guid FeedId, long Position);
