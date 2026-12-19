namespace Gloaming.Messaging;

/// <summary>A claimed outbox row's stored failure counts, read under its lock before failure
/// accounting.</summary>
/// <param name="FailureCount">The stored lifetime failure count.</param>
/// <param name="FailuresSinceRedrive">The stored failures since the latest operator
/// retry.</param>
public readonly record struct FailureCounts(long FailureCount, long FailuresSinceRedrive);
