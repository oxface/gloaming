using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Checks a context's current transaction against a <see cref="ParticipationTransaction"/>
/// requirement.
/// </summary>
/// <remarks>
/// <see cref="ParticipationScope{TProposal}.RequireTransaction"/> runs this check. A row-keyed
/// capability, which keeps its own transaction association and messages, calls it directly. It pins
/// and latches nothing and issues no command.
/// </remarks>
public static class ParticipationTransactions
{
    /// <summary>Returns the context's current transaction when it meets the requirement.</summary>
    /// <param name="database">The context whose current transaction is checked.</param>
    /// <param name="requirement">The requirement the transaction must meet.</param>
    /// <returns>
    /// The current transaction wrapper, or <see langword="null"/> when there is none or it doesn't
    /// meet the requirement, including when its native transaction has ended underneath it.
    /// </returns>
    /// <remarks>
    /// A provider exception other than <see cref="InvalidOperationException"/> from the native
    /// transaction's <see cref="DbTransaction.IsolationLevel"/> or
    /// <see cref="DbTransaction.Connection"/> propagates.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The requirement is undefined.</exception>
    public static IDbContextTransaction? Current(
        DbContext database,
        ParticipationTransaction requirement
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        if (!Enum.IsDefined(requirement))
            throw new ArgumentOutOfRangeException(nameof(requirement));

        // Core EF exposes the native transaction through the same accessor as the relational
        // GetDbTransaction extension, and enlistment through GetEnlistedTransaction.
        if (
            database.Database.CurrentTransaction is not { } current
            || current is not IInfrastructure<DbTransaction> { Instance: { } native }
            || Active(native) is not { } isolation
        )
            return null;

        if (
            requirement != ParticipationTransaction.Pinned
            && (
                Transaction.Current is not null
                || database.Database.GetEnlistedTransaction() is not null
            )
        )
            return null;

        if (
            requirement == ParticipationTransaction.NativeReadCommitted
            && isolation != System.Data.IsolationLevel.ReadCommitted
        )
            return null;

        return current;
    }

    // The isolation level of a native transaction that still has its connection, or null for one
    // the provider reports as unusable. EF's wrapper stays current when the native transaction ends
    // underneath it. Npgsql refuses the isolation level of a completed transaction, and both
    // members of a disposed one, with InvalidOperationException; the ObjectDisposedException it
    // throws derives from that. Npgsql after a close, SqlClient and Microsoft.Data.Sqlite return
    // no connection.
    private static System.Data.IsolationLevel? Active(DbTransaction native)
    {
        try
        {
            var isolation = native.IsolationLevel;
            return native.Connection is null ? null : isolation;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
