namespace Gloaming.EventSourcing.StorageAuthoring;

/// <summary>The head and entries that a database package's read step returns to
/// <see cref="EventFeed"/>.</summary>
/// <param name="Head">The head, or null when no head row exists.</param>
/// <param name="Entries">The entries in feed order.</param>
public sealed record RetainedFeedPage(
    RetainedFeedHead? Head,
    IReadOnlyList<RetainedFeedEntry> Entries
);
