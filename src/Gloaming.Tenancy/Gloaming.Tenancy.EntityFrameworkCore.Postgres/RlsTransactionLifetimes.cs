using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// One for the application's service provider, so that a context of any of its scopes finds the EF
// transactions that contexts of the application began and initialized; another provider has its own.
// Keyed by DbTransaction, which Npgsql reuses for as long as the physical connection. A record
// covers exactly one EF transaction that its owner observed. The owner's commit or rollback, also a
// failed one, removes it. A new begin on the same DbTransaction replaces it, so an adopter's record
// stops matching even though Npgsql reuses the object. IsOpen also asks the owner's EF connection,
// which observes disposal of the transaction or the context.
// The record holds both weakly: the owner's interceptor keeps the lifetime for as long as the
// owner's context lives, and an adopter keeps the one it joined, so a transaction that nobody ended
// keeps no context alive.
internal sealed class RlsTransactionLifetimes
{
    private readonly ConditionalWeakTable<
        DbTransaction,
        WeakReference<RlsTransactionLifetime>
    > _open = new();

    // Makes the comparison and the removal in Ended one step beside the Began of another scope.
    private readonly Lock _change = new();

    internal void Began(RlsTransactionLifetime lifetime)
    {
        lock (_change)
            _open.AddOrUpdate(lifetime.Native, new(lifetime));
    }

    // Removes only this lifetime; a newer lifetime on the same DbTransaction stays recorded.
    internal void Ended(RlsTransactionLifetime lifetime)
    {
        lock (_change)
        {
            if (ReferenceEquals(Find(lifetime.Native), lifetime))
                _open.Remove(lifetime.Native);
        }
    }

    internal RlsTransactionLifetime? Find(DbTransaction native) =>
        _open.TryGetValue(native, out var recorded) && recorded.TryGetTarget(out var lifetime)
            ? lifetime
            : null;

    // Open while it is the current record for its DbTransaction, the owner's EF connection still
    // holds the transaction that began it, and that DbTransaction hasn't gone with its physical
    // connection to another lease.
    internal bool IsOpen(RlsTransactionLifetime lifetime) =>
        ReferenceEquals(Find(lifetime.Native), lifetime)
        && lifetime.Owner.CurrentTransaction is { } current
        && current.TransactionId == lifetime.TransactionId
        && ReferenceEquals(current.GetDbTransaction(), lifetime.Native)
        && ReferenceEquals(lifetime.Native.Connection, lifetime.Owner.DbConnection);
}
