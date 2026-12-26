namespace Gloaming.EventSourcing;

/// <summary>A read step's head and entries. Exchanged between <see cref="EventFeed"/> and its
/// database packages' steps.</summary>
/// <param name="Head">The head, or null when no head row exists.</param>
/// <param name="Entries">The entries in feed order.</param>
public sealed record RetainedFeedPage(
    RetainedFeedHead? Head,
    IReadOnlyList<RetainedFeedEntry> Entries
);
