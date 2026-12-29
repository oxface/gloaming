using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>Finds the caller's open transaction on a context, for work that must commit or roll
/// back with it.</summary>
/// <remarks>
/// EF keeps <see cref="DatabaseFacade.CurrentTransaction"/> after the ADO.NET transaction was
/// committed, rolled back or disposed underneath it, or its connection closed. A capability that
/// checks only that property goes on without a transaction.
/// </remarks>
public static class CallerTransaction
{
    /// <summary>Returns the context's current transaction while its ADO.NET transaction is
    /// open.</summary>
    /// <remarks>
    /// <para>Compare the result with a transaction kept from an earlier step to learn whether that
    /// one is still the caller's. The check runs no statement and requires no isolation
    /// level.</para>
    /// <para>
    /// A transaction that was ended and replaced by a new one counts as open where the driver
    /// reuses its transaction object, as Npgsql does. With pooling, the replacement can belong to
    /// another connection: the transaction was disposed and its connection closed, and another
    /// connection then took the same session and began one. A transaction that was ended with SQL
    /// text counts as open where the driver neither refuses its isolation level nor clears its
    /// connection, as Microsoft.Data.Sqlite does.
    /// </para>
    /// </remarks>
    /// <param name="database">The caller's context.</param>
    /// <returns>The transaction, or null when the context has none or it has ended.</returns>
    public static IDbContextTransaction? FindOpen(DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        if (
            database.Database.CurrentTransaction is not { } current
            || current is not IInfrastructure<DbTransaction> { Instance: { } native }
        )
            return null;

        // Reading the isolation level is the probe, whatever the level is: a driver that keeps the
        // connection of an ended transaction refuses it with InvalidOperationException, or with
        // ObjectDisposedException, which derives from it. The others return no connection.
        try
        {
            _ = native.IsolationLevel;

            return native.Connection is null ? null : current;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
