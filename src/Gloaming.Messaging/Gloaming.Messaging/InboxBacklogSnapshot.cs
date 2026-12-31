namespace Gloaming.Messaging;

/// <summary>The unfinished work of an inbox by subscription, compared with one database time, as far as
/// the reader can see it.</summary>
/// <remarks>The counts are one committed state only where the database reads one: on PostgreSQL, on SQLite
/// and on SQL Server with <c>READ_COMMITTED_SNAPSHOT</c> on. With it off, a delivery that
/// changes during the read can be counted twice or not at all.</remarks>
/// <param name="ObservedAt">The one database time that every row was compared with.</param>
/// <param name="Subscriptions">One entry for each subscription that has waiting or dead-lettered
/// deliveries, in the database's order of keys. A subscription without either has no
/// entry.</param>
public sealed record InboxBacklogSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<InboxSubscriptionBacklog> Subscriptions
);
