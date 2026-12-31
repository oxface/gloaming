namespace Gloaming.Messaging;

/// <summary>The pending due intents of one table at one moment, by scope, as far as the reader can see
/// them.</summary>
/// <param name="ObservedAt">The database time by which every row was counted.</param>
/// <param name="Scopes">One entry for each scope that has pending occurrences, in the database's order
/// of keys. A scope without any has no entry.</param>
public sealed record DueIntentBacklogSnapshot(
    DateTimeOffset ObservedAt,
    IReadOnlyList<DueIntentScopeBacklog> Scopes
);
