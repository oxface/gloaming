namespace Gloaming.EventSourcing;

/// <summary>One page of committed events, the cursor to continue from and the feed head.</summary>
/// <param name="Events">The committed events after the read cursor in feed order, within the page
/// limits.</param>
/// <param name="Next">The cursor to store once the page is accepted: after the last event when
/// <paramref name="HasMore"/> is true, otherwise a fence at
/// <paramref name="ObservedHead"/>.</param>
/// <param name="ObservedHead">The committed feed head position in this read's snapshot.</param>
/// <param name="HasMore">Whether the page limits held back an event at or before
/// <paramref name="ObservedHead"/>.</param>
public sealed record FeedPage(
    IReadOnlyList<FeedEvent> Events,
    FeedCursor Next,
    long ObservedHead,
    bool HasMore
);
