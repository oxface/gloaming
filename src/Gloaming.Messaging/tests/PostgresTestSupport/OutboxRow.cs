using System.Text.Json;

namespace Gloaming.Messaging.TestSupport;

public sealed class OutboxRow
{
    public Guid MessageId { get; private set; }
    public string RouteKey { get; private set; } = null!;
    public string MessageName { get; private set; } = null!;
    public int SchemaVersion { get; private set; }
    public JsonElement Payload { get; private set; }
    public string? TenantKey { get; private set; }
    public string? CorrelationId { get; private set; }
    public string? CausationId { get; private set; }
    public string? TraceParent { get; private set; }
    public string? TraceState { get; private set; }
    public DateTimeOffset QueuedAt { get; private set; }
    public DateTimeOffset AvailableAt { get; private set; }
    public DateTimeOffset? DispatchedAt { get; private set; }
    public Guid? LeaseToken { get; private set; }
    public DateTimeOffset? LeaseUntil { get; private set; }
    public long Attempts { get; private set; }
    public long Revision { get; private set; }
    public long FailureCount { get; private set; }
    public long FailuresSinceRedrive { get; private set; }
    public DateTimeOffset? LastFailedAt { get; private set; }
    public string? LastFailureCode { get; private set; }
    public DateTimeOffset? DeadLetteredAt { get; private set; }
    public long RedriveCount { get; private set; }
    public DateTimeOffset? LastRedrivenAt { get; private set; }
}
