using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Json;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>
/// One audit entry that the consumer builds and stages: who did what to which subject, and with
/// what outcome.
/// </summary>
/// <remarks>
/// The consumer decides which actions are audited, classifies what goes into the entry and vouches
/// for the attribution.
/// </remarks>
public sealed class AuditEntry
{
    /// <summary>Creates an entry, with its own copy of the details.</summary>
    /// <remarks>
    /// <paramref name="occurredAt"/> is converted to UTC. It says when the action happened, not
    /// when its transaction committed. Each text is at most 256 UTF-16 code units.
    /// </remarks>
    /// <param name="id">The entry's ID, which the consumer assigns.</param>
    /// <param name="occurredAt">When the audited action happened.</param>
    /// <param name="attribution">The actor who acted and, if any, the initiator.</param>
    /// <param name="source">The consumer's name for where the action came from.</param>
    /// <param name="action">The consumer's name for the action.</param>
    /// <param name="subjectType">The consumer's name for the kind of business subject.</param>
    /// <param name="subjectKey">
    /// The subject's key, or null when the action concerns no single subject.
    /// </param>
    /// <param name="schemaVersion">The consumer's version of the details' shape, from 1.</param>
    /// <param name="details">
    /// The details of the action, which the consumer has judged safe to keep.
    /// </param>
    /// <param name="outcome">The consumer's name for the outcome.</param>
    /// <param name="reasonCode">The consumer's code that explains the outcome, if any.</param>
    /// <param name="tenantKey">The tenant the action belongs to, if any.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="id"/> is empty, or <paramref name="schemaVersion"/> is not positive.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="attribution"/>, <paramref name="source"/>, <paramref name="action"/>,
    /// <paramref name="subjectType"/> or <paramref name="outcome"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A text is blank, <paramref name="details"/> is undefined or JSON <c>null</c>, or a text
    /// fails <c>Gloaming.Json.TextAdmission</c>: it is longer than 256 UTF-16 code units, or
    /// contains NUL or an unpaired surrogate, which PostgreSQL text cannot store.
    /// </exception>
    /// <exception cref="JsonException">
    /// <paramref name="details"/> fails <c>Gloaming.Json.JsonAdmission</c>: it nests more than 64
    /// JSON containers, contains a number or string PostgreSQL JSONB cannot store, repeats a
    /// property name within one object, or contains a number whose positional form is more than
    /// 320 characters longer than written. Staging checks their size.
    /// </exception>
    public AuditEntry(
        Guid id,
        DateTimeOffset occurredAt,
        ActorContext attribution,
        string source,
        string action,
        string subjectType,
        string? subjectKey,
        int schemaVersion,
        JsonElement details,
        string outcome = "accepted",
        string? reasonCode = null,
        string? tenantKey = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentNullException.ThrowIfNull(attribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectType);
        if (subjectKey is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(subjectKey);

        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        if (details.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new ArgumentException(
                "An audit requires non-null JSON details.",
                nameof(details)
            );
        if (reasonCode is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        if (tenantKey is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(tenantKey);

        // The entry's text follows the message envelope rule: PostgreSQL text must store it, and
        // the length bound keeps the subject-timeline index entry within the B-tree limit.
        TextAdmission.Admit(source, nameof(source));
        TextAdmission.Admit(action, nameof(action));
        TextAdmission.Admit(subjectType, nameof(subjectType));
        TextAdmission.Admit(subjectKey, nameof(subjectKey));
        TextAdmission.Admit(outcome, nameof(outcome));
        TextAdmission.Admit(reasonCode, nameof(reasonCode));
        TextAdmission.Admit(tenantKey, nameof(tenantKey));

        // The message and event payload rule: a provider's default JSON reader handles at most
        // 64 containers. The staging store bounds the size.
        var admitted = JsonAdmission.Admit(details, "audit details value");

        Id = id;
        OccurredAt = occurredAt.ToUniversalTime();
        Attribution = attribution;
        Source = source;
        Action = action;
        SubjectType = subjectType;
        SubjectKey = subjectKey;
        Outcome = outcome;
        SchemaVersion = schemaVersion;
        Details = admitted;
        ReasonCode = reasonCode;
        TenantKey = tenantKey;
    }

    /// <summary>The entry's ID, which the consumer assigned.</summary>
    public Guid Id { get; }

    /// <summary>When the audited action happened, in UTC, as the consumer gave it.</summary>
    /// <remarks>It is not the commit time.</remarks>
    public DateTimeOffset OccurredAt { get; }

    /// <summary>The actor who acted and, if any, the initiator.</summary>
    public ActorContext Attribution { get; }

    /// <summary>The consumer's name for where the action came from.</summary>
    public string Source { get; }

    /// <summary>The consumer's name for the action.</summary>
    /// <remarks>Nothing infers which actions must be audited.</remarks>
    public string Action { get; }

    /// <summary>The consumer's name for the kind of business subject.</summary>
    public string SubjectType { get; }

    /// <summary>The subject's key, or null when the action concerns no single subject.</summary>
    public string? SubjectKey { get; }

    /// <summary>The consumer's name for the outcome, <c>accepted</c> unless set.</summary>
    /// <remarks>It does not by itself show that the change committed.</remarks>
    public string Outcome { get; }

    /// <summary>The consumer's version of the details' shape, from 1.</summary>
    public int SchemaVersion { get; }

    /// <summary>The details of the action, which the consumer judged safe to keep.</summary>
    public JsonElement Details { get; }

    /// <summary>The consumer's code that explains the outcome, if any.</summary>
    public string? ReasonCode { get; }

    /// <summary>The tenant the action belongs to, if any.</summary>
    /// <remarks>It neither admits the tenant nor authorizes anyone to read the entry.</remarks>
    public string? TenantKey { get; }
}
