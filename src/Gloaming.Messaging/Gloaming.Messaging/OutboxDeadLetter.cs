namespace Gloaming.Messaging;

/// <summary>Detached current dead-letter metadata; excludes payload, tenant, diagnostic context, lease token and exception text.</summary>
/// <param name="MessageId">The message's identity in the outbox.</param>
/// <param name="RouteKey">The logical route the message was enqueued with.</param>
/// <param name="MessageName">Wire contract alias.</param>
/// <param name="SchemaVersion">Wire contract version.</param>
/// <param name="Revision">Observed lifecycle revision, rechecked by a redrive.</param>
/// <param name="Attempts">Committed claims, including abandoned claims; not confirmed failures.</param>
/// <param name="FailureCount">Lifetime committed publisher-exception and envelope-rebuild failure observations.</param>
/// <param name="FailuresSinceRedrive">Such observations since the latest applied redrive.</param>
/// <param name="QueuedAt">Original database insertion time.</param>
/// <param name="DeadLetteredAt">Database time automatic claims stopped.</param>
/// <param name="LastFailureCode">Latest consumer-safe reason.</param>
/// <param name="LastFailedAt">Database time of the latest recorded exception observation.</param>
/// <param name="RedriveCount">Applied operator redrives.</param>
/// <param name="LastRedrivenAt">Database time of the latest applied redrive, if any.</param>
public sealed record OutboxDeadLetter(
    Guid MessageId,
    string RouteKey,
    string MessageName,
    int SchemaVersion,
    long Revision,
    long Attempts,
    long FailureCount,
    long FailuresSinceRedrive,
    DateTimeOffset QueuedAt,
    DateTimeOffset DeadLetteredAt,
    string LastFailureCode,
    DateTimeOffset LastFailedAt,
    long RedriveCount,
    DateTimeOffset? LastRedrivenAt
) : IDeadLetter;
