using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.TestSupport;

public sealed class DueIntentRow
{
    public string ScopeKey { get; private set; } = null!;
    public Guid ScheduleId { get; private set; }
    public Guid OccurrenceId { get; private set; }
    public DateTimeOffset DueAt { get; private set; }
    public DueIntentState State { get; private set; }
    public DateTimeOffset? ClosedAt { get; private set; }
    public Guid MessageId { get; private set; }
    public string RouteKey { get; private set; } = null!;
    public string MessageName { get; private set; } = null!;
    public int SchemaVersion { get; private set; }
    public string Payload { get; private set; } = null!;
    public string? TenantKey { get; private set; }
}
