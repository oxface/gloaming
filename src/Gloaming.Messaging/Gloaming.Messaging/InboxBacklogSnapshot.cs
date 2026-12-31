namespace Gloaming.Messaging;

/// <summary>The unfinished work of an inbox at one moment, by subscription, as far as the reader can
/// see it.</summary>
/// <param name="ObservedAt">The database time by which every row was counted.</param>
/// <param name="Subscriptions">One entry for each subscription that has waiting or dead-lettered
/// deliveries, in the database's order of keys. A subscription without either has no
/// entry.</param>
public sealed record InboxBacklogSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<InboxSubscriptionBacklog> Subscriptions
);
