using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// Scoped with the interceptors: the EF transactions that selected contexts in this operation
// scope began and initialized, keyed by native transaction. Each record covers exactly one
// owner-observed EF transaction lifetime. Commit, rollback or a failed commit/rollback by the
// owner removes it. A new begin on the same native object replaces it, so a record held by an
// adopter stops matching even though Npgsql reuses the native object. The owner's EF connection
// is also consulted, which observes dispose and owner-context disposal. This is per-owner
// lifetime state only, not lifecycle state shared across participants. Adoption consults only
// this scope's records; the end check consults RlsTransactionOwners, which every scope shares.
internal sealed class RlsTransactionLifetimes
{
    private readonly ConditionalWeakTable<DbTransaction, RlsTransactionLifetime> _open = new();

    internal void Began(RlsTransactionLifetime lifetime)
    {
        _open.AddOrUpdate(lifetime.Native, lifetime);
        RlsTransactionOwners.Began(lifetime);
    }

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
        && RlsTransactionOwners.Holds(lifetime.Owner, lifetime.TransactionId, lifetime.Native);
}

// Process-wide, for the end check only: the owner of the latest initialized lifetime on each
// native transaction. A context built with another operation scope's or root's provider can't
// see this scope's lifetimes, and with no setting it adopts the native transaction freely, so
// its commit or rollback is checked against this shared record instead. The record matches
// only while the owner's EF connection still holds the EF transaction that began it, so an
// ended lifetime needs no removal; a later initialized begin on the same native object
// replaces it. The owner's EF connection is held weakly, because Npgsql keeps a pooled native
// object alive with its connector; a collected owner holds no open lifetime.
internal static class RlsTransactionOwners
{
    private static readonly ConditionalWeakTable<DbTransaction, Owner> s_latest = new();

    private sealed class Owner(Guid transactionId, IRelationalConnection connection)
    {
        internal Guid TransactionId { get; } = transactionId;
        internal WeakReference<IRelationalConnection> Connection { get; } = new(connection);
    }

    internal static void Began(RlsTransactionLifetime lifetime) =>
        s_latest.AddOrUpdate(lifetime.Native, new(lifetime.TransactionId, lifetime.Owner));

    // True while another EF transaction or EF connection than the ending one holds an open
    // owner lifetime on this native transaction.
    internal static bool HeldByAnother(
        DbTransaction native,
        Guid endingTransactionId,
        IRelationalConnection? ending
    ) =>
        s_latest.TryGetValue(native, out var latest)
        && latest.Connection.TryGetTarget(out var owner)
        && Holds(owner, latest.TransactionId, native)
        && (latest.TransactionId != endingTransactionId || !ReferenceEquals(owner, ending));

    internal static bool Holds(
        IRelationalConnection owner,
        Guid transactionId,
        DbTransaction native
    ) =>
        owner.CurrentTransaction is { } current
        && current.TransactionId == transactionId
        && ReferenceEquals(current.GetDbTransaction(), native);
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
