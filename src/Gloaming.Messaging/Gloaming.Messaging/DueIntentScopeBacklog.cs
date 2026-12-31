namespace Gloaming.Messaging;

/// <summary>Counts of one scope's pending due intents in a
/// <see cref="DueIntentBacklogSnapshot"/>.</summary>
/// <param name="ScopeKey">The scope.</param>
/// <param name="Pending">Occurrences that are neither released nor suppressed, due or not.</param>
/// <param name="Late">Pending occurrences whose due instant has come, by the database's
/// clock.</param>
/// <param name="OldestDueAt">The earliest due instant of a pending occurrence. It is in the future when
/// none is late.</param>
public sealed record DueIntentScopeBacklog(
    string ScopeKey,
    long Pending,
    long Late,
    DateTimeOffset OldestDueAt
);
