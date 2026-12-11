using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// Scoped with the interceptors: the EF transactions that selected contexts in this operation
// scope began and initialized, keyed by native transaction. Each record covers exactly one
// owner-observed EF transaction lifetime. Commit, rollback or a failed commit/rollback by the
// owner removes it; no other context carrying the interceptor can end it. A new begin on the
// same native object replaces it, so a record held by an adopter stops matching even though
// Npgsql reuses the native object. The owner's EF connection is also consulted, which observes
// dispose and owner-context disposal. This is per-owner lifetime state only, not lifecycle
// state shared across participants.
internal sealed class RlsTransactionLifetimes
{
    private readonly ConditionalWeakTable<DbTransaction, RlsTransactionLifetime> _open = new();

    internal void Began(RlsTransactionLifetime lifetime) =>
        _open.AddOrUpdate(lifetime.Native, lifetime);

    // Removes only this lifetime; a newer lifetime on the same native object stays recorded.
    internal void Ended(RlsTransactionLifetime lifetime)
    {
        if (ReferenceEquals(Find(lifetime.Native), lifetime))
            _open.Remove(lifetime.Native);
    }

    internal RlsTransactionLifetime? Find(DbTransaction native) =>
        _open.TryGetValue(native, out var lifetime) ? lifetime : null;

    // Open while it is the current record for its native transaction and the owner's EF
    // connection still holds the transaction that began it.
    internal bool IsOpen(RlsTransactionLifetime lifetime) =>
        ReferenceEquals(Find(lifetime.Native), lifetime)
        && lifetime.Owner.CurrentTransaction is { } current
        && current.TransactionId == lifetime.TransactionId
        && ReferenceEquals(current.GetDbTransaction(), lifetime.Native);
}

internal sealed class RlsTransactionLifetime(
    DbTransaction native,
    Guid transactionId,
    IRelationalConnection owner,
    string setting,
    string tenant
)
{
    internal DbTransaction Native { get; } = native;
    internal Guid TransactionId { get; } = transactionId;
    internal IRelationalConnection Owner { get; } = owner;
    internal string Setting { get; } = setting;
    internal string Tenant { get; } = tenant;
}
