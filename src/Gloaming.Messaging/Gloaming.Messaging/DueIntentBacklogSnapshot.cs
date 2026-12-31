namespace Gloaming.Messaging;

/// <summary>The pending due intents of one table by scope, compared with one database time, as far as the
/// reader can see them.</summary>
/// <remarks>On PostgreSQL, on SQLite and on SQL Server with <c>READ_COMMITTED_SNAPSHOT</c> on, the
/// counts are of one snapshot plus the caller's own uncommitted writes. With
/// <c>READ_COMMITTED_SNAPSHOT</c> off, the read locks as it goes and can mix states: some of the
/// changes made meanwhile can be counted and others not.</remarks>
/// <param name="ObservedAt">The one database time that every row was compared with.</param>
/// <param name="Scopes">One entry for each scope that has pending occurrences, in the database's order
/// of keys. A scope without any has no entry.</param>
public sealed record DueIntentBacklogSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<DueIntentScopeBacklog> Scopes
);
