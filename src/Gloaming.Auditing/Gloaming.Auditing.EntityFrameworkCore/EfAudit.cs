using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Stages audit entries in a context, to be saved in the caller's transaction.</summary>
/// <typeparam name="TContext">The context whose model maps the audit record.</typeparam>
public sealed class EfAudit<TContext> : IAudit<TContext>
    where TContext : DbContext
{
    private readonly TContext _database;
    private readonly int _maxDetailsBytes;

    /// <summary>Creates a stager for one context.</summary>
    /// <remarks>The context's model must map the audit record. No connection is opened.</remarks>
    /// <param name="database">The context whose model configures the audit record.</param>
    /// <param name="maxDetailsBytes">The most UTF-8 bytes of JSON text an entry's details can
    /// have; staging refuses larger details.</param>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context's model does not configure the audit
    /// record.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxDetailsBytes"/> is not
    /// positive.</exception>
    public EfAudit(TContext database, int maxDetailsBytes = JsonAdmission.DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDetailsBytes);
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

        _database = database;
        _maxDetailsBytes = maxDetailsBytes;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, or already
    /// tracks an entry with the same ID.</exception>
    /// <exception cref="System.Text.Json.JsonException">The entry's details are longer than this
    /// store's budget; nothing is staged.</exception>
    public void Stage(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        JsonAdmission.AdmitSize(entry.Details, "audit details value", _maxDetailsBytes);

        var transaction = CallerTransaction.FindOpen(_database)
            ?? throw new InvalidOperationException(
                "Audit staging requires the caller's open transaction."
            );

        _database.Set<AuditRecord>().Add(AuditRecord.Create(entry, transaction));
    }
}
