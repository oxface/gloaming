namespace Gloaming.Messaging;

/// <summary>The unfinished work of an inbox by subscription, compared with one database time, as far as
/// the reader can see it.</summary>
/// <remarks>On PostgreSQL, on SQLite and on SQL Server with <c>READ_COMMITTED_SNAPSHOT</c> on, the
/// counts are of one snapshot plus the caller's own uncommitted writes. With
/// <c>READ_COMMITTED_SNAPSHOT</c> off, the read locks as it goes and can mix states: a delivery that
/// changes meanwhile can be counted twice or not at all.</remarks>
/// <param name="ObservedAt">The one database time that every row was compared with.</param>
/// <param name="Subscriptions">One entry for each subscription that has waiting or dead-lettered
/// deliveries, in the database's order of keys. A subscription without either has no
/// entry.</param>
public sealed record InboxBacklogSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<InboxSubscriptionBacklog> Subscriptions
);
