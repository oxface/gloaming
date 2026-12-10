using System.Runtime.CompilerServices;
using System.Text.Json;
using Gloaming.ActorIdentity;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Provided durable envelope. Consumer code owns queries, visibility and privileged retention.</summary>
public sealed class AuditRecord
{
    private AuditRecord() { }

    internal static AuditRecord Create(AuditEntry entry) =>
        new()
        {
            Id = entry.Id,
            OccurredAt = entry.OccurredAt,
            ActorKind = entry.Attribution.Actor.Kind,
            ActorKey = entry.Attribution.Actor.Id?.Value,
            InitiatorKind = entry.Attribution.Initiator?.Kind,
            InitiatorKey = entry.Attribution.Initiator?.Id?.Value,
            Source = entry.Source,
            Action = entry.Action,
            SubjectType = entry.SubjectType,
            SubjectKey = entry.SubjectKey,
            Outcome = entry.Outcome,
            SchemaVersion = entry.SchemaVersion,
            Details = entry.Details,
            ReasonCode = entry.ReasonCode,
            TenantKey = entry.TenantKey,
        };

    /// <summary>Consumer-assigned audit entry identity.</summary>
    public Guid Id { get; private set; }

    /// <summary>Consumer-supplied UTC time of the selected audited action, not a database commit timestamp.</summary>
    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>The persisted executing actor kind.</summary>
    public ActorKind ActorKind { get; private set; }

    /// <summary>Opaque executing actor key, absent for explicit anonymity.</summary>
    public string? ActorKey { get; private set; }

    /// <summary>Optional persisted kind of the trusted initiating actor.</summary>
    public ActorKind? InitiatorKind { get; private set; }

    /// <summary>Optional opaque trusted initiating actor key.</summary>
    public string? InitiatorKey { get; private set; }

    /// <summary>Consumer-owned source vocabulary for the audited action.</summary>
    public string Source { get; private set; } = null!;

    /// <summary>Consumer-owned action name; staging does not infer which actions must be audited.</summary>
    public string Action { get; private set; } = null!;

    /// <summary>Consumer-owned type of the business subject.</summary>
    public string SubjectType { get; private set; } = null!;

    /// <summary>Optional consumer-owned identity of the audited subject.</summary>
    public string? SubjectKey { get; private set; }

    /// <summary>The consumer-selected audited outcome; it does not independently establish commit.</summary>
    public string Outcome { get; private set; } = null!;

    /// <summary>Positive version of the consumer safe-details schema.</summary>
    public int SchemaVersion { get; private set; }

    /// <summary>The retained JSON value of consumer-classified safe details.</summary>
    public JsonElement Details { get; private set; }

    /// <summary>Optional safe consumer reason code, independent of exception text.</summary>
    public string? ReasonCode { get; private set; }

    /// <summary>Optional opaque tenant attribution; it neither admits the tenant nor authorizes reading this audit.</summary>
    public string? TenantKey { get; private set; }

    // EF entities retain reference identity. JSON must be compared explicitly: record
    // equality would compare JsonElement backing storage, not its contents. The pending
    // envelope guard preserves exact captured JSON text, rather than JSONB equivalence.
    internal bool MatchesPending(AuditEntry entry) =>
        MatchesEnvelope(entry)
        && OccurredAt == entry.OccurredAt
        && Details.ValueKind != JsonValueKind.Undefined
        && Details.GetRawText() == entry.Details.GetRawText();

    internal bool MatchesStored(AuditEntry entry, bool useNpgsqlTimestampPrecision, bool jsonb) =>
        MatchesEnvelope(entry)
        && MatchesStoredTime(entry.OccurredAt, useNpgsqlTimestampPrecision)
        && Details.ValueKind != JsonValueKind.Undefined
        && (
            JsonElement.DeepEquals(Details, entry.Details)
            || (jsonb && MatchesJsonb(Details, entry.Details))
        );

    private static bool MatchesJsonb(JsonElement stored, JsonElement staged)
    {
        if (stored.ValueKind != staged.ValueKind)
            return false;

        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (stored.ValueKind == JsonValueKind.Array)
            return stored.GetArrayLength() == staged.GetArrayLength()
                && stored
                    .EnumerateArray()
                    .Zip(staged.EnumerateArray())
                    .All(pair => MatchesJsonb(pair.First, pair.Second));

        if (stored.ValueKind != JsonValueKind.Object)
            return JsonElement.DeepEquals(stored, staged);

        // jsonb keeps the last value of each property name, including in nested objects.
        var expected = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in staged.EnumerateObject())
            expected[property.Name] = property.Value;

        foreach (var property in stored.EnumerateObject())
        {
            if (
                !expected.Remove(property.Name, out var value)
                || !MatchesJsonb(property.Value, value)
            )
                return false;
        }

        return expected.Count == 0;
    }

    private bool MatchesStoredTime(DateTimeOffset staged, bool useNpgsqlTimestampPrecision)
    {
        if (OccurredAt == staged)
            return true;

        if (!useNpgsqlTimestampPrecision || staged == DateTimeOffset.MaxValue)
            return false;

        // Npgsql encodes signed whole microseconds from PostgreSQL's 2000-01-01 UTC epoch.
        var epoch = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var ticks = (staged - epoch).Ticks;
        return OccurredAt == staged.AddTicks(-(ticks % TimeSpan.TicksPerMicrosecond));
    }

    private bool MatchesEnvelope(AuditEntry entry) =>
        Id == entry.Id
        && ActorKind == entry.Attribution.Actor.Kind
        && ActorKey == entry.Attribution.Actor.Id?.Value
        && InitiatorKind == entry.Attribution.Initiator?.Kind
        && InitiatorKey == entry.Attribution.Initiator?.Id?.Value
        && Source == entry.Source
        && Action == entry.Action
        && SubjectType == entry.SubjectType
        && SubjectKey == entry.SubjectKey
        && Outcome == entry.Outcome
        && SchemaVersion == entry.SchemaVersion
        && ReasonCode == entry.ReasonCode
        && TenantKey == entry.TenantKey;
}
