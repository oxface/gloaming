using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Associates an explicitly selected audit with its owning native context and transaction.</summary>
public sealed class EfAudit<TDbContext> : IAudit<TDbContext>
    where TDbContext : DbContext
{
    private readonly TDbContext database;
    private readonly int maximumDetailsBytes;

    /// <summary>Requires explicit model configuration; opens no connection.</summary>
    /// <param name="database">The context whose model configures the audit record.</param>
    /// <param name="maximumDetailsBytes">The most UTF-8 bytes of JSON text an entry's details can
    /// have; staging refuses larger details.</param>
    /// <exception cref="InvalidOperationException">The context's model does not configure the audit
    /// record.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumDetailsBytes"/> is not
    /// positive.</exception>
    public EfAudit(TDbContext database, int maximumDetailsBytes = JsonAdmission.DefaultMaximumBytes)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDetailsBytes);
        if (
            database
                .Model.FindEntityType(typeof(AuditRecord))
                ?.FindAnnotation(AuditModelMetadata.EntityAnnotation)
                ?.Value
            is not true
        )
            throw new InvalidOperationException(
                "Configure this context's audit model before staging."
            );

        this.database = database;
        this.maximumDetailsBytes = maximumDetailsBytes;
    }

    /// <inheritdoc />
    /// <exception cref="System.Text.Json.JsonException">The entry's details are longer than this
    /// store's budget; nothing is staged.</exception>
    public void Stage(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        JsonAdmission.AdmitSize(entry.Details, "audit details value", maximumDetailsBytes);
        var transaction = ParticipationTransactions.Current(
            database,
            ParticipationTransaction.Pinned
        )
            ?? throw new InvalidOperationException(
                "Audit staging requires an active native EF transaction."
            );

        var row = AuditRecord.Create(entry);
        AuditStageRegistry.Register(database, row, entry, transaction);
        database.Set<AuditRecord>().Add(row);
    }
}
