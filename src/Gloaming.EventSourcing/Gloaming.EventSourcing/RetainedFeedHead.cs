namespace Gloaming.EventSourcing;

/// <summary>The feed head a step read: the installed protocol, feed identity and committed head
/// position. Exchanged between <see cref="EventFeed"/> and its database packages' steps.</summary>
/// <param name="Protocol">The installed feed protocol.</param>
/// <param name="FeedId">The installed feed identity.</param>
/// <param name="Position">The committed head position.</param>
public sealed record RetainedFeedHead(int Protocol, Guid FeedId, long Position);
