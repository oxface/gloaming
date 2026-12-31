namespace Gloaming.Messaging;

/// <summary>The pending due intents of one table by scope, compared with one database time, as far as the
/// reader can see them.</summary>
/// <remarks>The counts are one committed state only where the database reads one: on PostgreSQL, on SQLite
/// and on SQL Server with <c>READ_COMMITTED_SNAPSHOT</c> on. With it off, some of the
/// changes made during the read can be counted and others not.</remarks>
/// <param name="ObservedAt">The one database time that every row was compared with.</param>
/// <param name="Scopes">One entry for each scope that has pending occurrences, in the database's order
/// of keys. A scope without any has no entry.</param>
public sealed record DueIntentBacklogSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<DueIntentScopeBacklog> Scopes
);
