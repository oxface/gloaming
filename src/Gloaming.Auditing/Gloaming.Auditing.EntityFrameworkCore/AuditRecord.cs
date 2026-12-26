using System.Text.Json;
using Gloaming.ActorIdentity;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>The stored row of one audit entry.</summary>
/// <remarks>
/// The consumer queries these rows and decides who reads them and how long they are kept. The
/// audit save guard refuses a tracked record that is modified or deleted.
/// </remarks>
public sealed class AuditRecord
{
    private AuditRecord() { }

    internal static AuditRecord Create(AuditEntry entry, IDbContextTransaction transaction) =>
        new()
        {
            StagingTransaction = transaction,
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

    /// <summary>The entry's ID, which the consumer assigned.</summary>
    public Guid Id { get; private set; }

    /// <summary>When the audited action happened, in UTC, as the consumer gave it.</summary>
    /// <remarks>It is not the commit time.</remarks>
    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>The kind of the actor who acted.</summary>
    public ActorKind ActorKind { get; private set; }

    /// <summary>The key of the actor who acted, or null for an anonymous actor.</summary>
    public string? ActorKey { get; private set; }

    /// <summary>The kind of the initiator, or null when the entry names none.</summary>
    public ActorKind? InitiatorKind { get; private set; }

    /// <summary>The key of the initiator, or null when there is none or it is anonymous.</summary>
    public string? InitiatorKey { get; private set; }

    /// <summary>The consumer's name for where the action came from.</summary>
    public string Source { get; private set; } = null!;

    /// <summary>The consumer's name for the action.</summary>
    public string Action { get; private set; } = null!;

    /// <summary>The consumer's name for the kind of business subject.</summary>
    public string SubjectType { get; private set; } = null!;

    /// <summary>The subject's key, or null when the action concerns no single subject.</summary>
    public string? SubjectKey { get; private set; }

    /// <summary>The consumer's name for the outcome.</summary>
    /// <remarks>It does not by itself show that the change committed.</remarks>
    public string Outcome { get; private set; } = null!;

    /// <summary>The consumer's version of the details' shape, from 1.</summary>
    public int SchemaVersion { get; private set; }

    /// <summary>The details of the action, which the consumer judged safe to keep.</summary>
    public JsonElement Details { get; private set; }

    /// <summary>The consumer's code that explains the outcome, if any.</summary>
    public string? ReasonCode { get; private set; }

    /// <summary>The tenant the action belongs to, if any.</summary>
    /// <remarks>It neither admits the tenant nor authorizes anyone to read the entry.</remarks>
    public string? TenantKey { get; private set; }

    // The EF transaction that staged this row; null for a row EF read. EF maps public properties
    // only, so this one has no column. The save guard compares the reference and nothing else: its
    // owner still commits and disposes the transaction.
    internal IDbContextTransaction? StagingTransaction { get; private init; }
}
