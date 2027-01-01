using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.EntityFrameworkCore;

/// <summary>Stages audit entries in the caller's transaction on one context.</summary>
/// <typeparam name="TContext">The context whose model maps the audit record.</typeparam>
public interface IAudit<TContext>
    where TContext : DbContext
{
    /// <summary>
    /// Adds one entry to the context's tracked changes, to be saved in the caller's transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Staging does no I/O and neither saves nor commits; the caller does both. It is not
    /// idempotent: staging an entry that the context already tracks is refused.
    /// </para>
    /// <para>
    /// <c>AddAudit</c> registers the save guard too; beside a registration of your own, call
    /// <see cref="AuditServiceCollectionExtensions.AddAuditSaveGuard{TContext}"/>. A save then
    /// throws <see cref="InvalidOperationException"/> when a tracked audit record was modified or
    /// deleted, or when an added one is saved outside the transaction that staged it.
    /// </para>
    /// </remarks>
    /// <param name="entry">The entry to stage.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, or already
    /// tracks an entry with the same ID.</exception>
    /// <exception cref="System.Text.Json.JsonException">The entry's details are longer than the
    /// store's budget; nothing is staged.</exception>
    void Stage(AuditEntry entry);
}
