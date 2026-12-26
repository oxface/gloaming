using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// Scoped with the interceptors: the EF transactions that contexts of this operation scope began
// and initialized, keyed by DbTransaction. A record covers exactly one EF transaction that its
// owner observed. The owner's commit or rollback, also a failed one, removes it. A new begin on
// the same DbTransaction replaces it, so an adopter's record stops matching even though Npgsql
// reuses the object. IsOpen also asks the owner's EF connection, which observes disposal of the
// transaction or the context.
internal sealed class RlsTransactionLifetimes
{
    private readonly ConditionalWeakTable<DbTransaction, RlsTransactionLifetime> _open = new();

    internal void Began(RlsTransactionLifetime lifetime) =>
        _open.AddOrUpdate(lifetime.Native, lifetime);

    // Removes only this lifetime; a newer lifetime on the same DbTransaction stays recorded.
    internal void Ended(RlsTransactionLifetime lifetime)
    {
        if (ReferenceEquals(Find(lifetime.Native), lifetime))
            _open.Remove(lifetime.Native);
    }

    internal RlsTransactionLifetime? Find(DbTransaction native) =>
        _open.TryGetValue(native, out var lifetime) ? lifetime : null;

    // Open while it is the current record for its DbTransaction and the owner's EF
    // connection still holds the transaction that began it.
    internal bool IsOpen(RlsTransactionLifetime lifetime) =>
        ReferenceEquals(Find(lifetime.Native), lifetime)
        && lifetime.Owner.CurrentTransaction is { } current
        && current.TransactionId == lifetime.TransactionId
        && ReferenceEquals(current.GetDbTransaction(), lifetime.Native);
}
