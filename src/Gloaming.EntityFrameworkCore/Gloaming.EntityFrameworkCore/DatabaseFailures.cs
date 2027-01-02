using System.Data.Common;

namespace Gloaming.EntityFrameworkCore;

/// <summary>Tells transient database failures from a stale version.</summary>
public static class DatabaseFailures
{
    /// <summary>Returns whether PostgreSQL ended the work with a serialization failure or a
    /// deadlock.</summary>
    /// <remarks>
    /// <para>True when the exception, or one that following <see cref="Exception.InnerException"/>
    /// from it reaches, is a <see cref="DbException"/> whose <see cref="DbException.SqlState"/> is
    /// 40001 (serialization failure) or 40P01 (deadlock), even beneath a wrapper that has none. Of an
    /// <see cref="AggregateException"/> that chain holds only the first inner exception. Npgsql 11
    /// reports both during a save as a
    /// <see cref="Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException"/>, although no version
    /// was stale.</para>
    /// <para>It covers PostgreSQL only. Microsoft.Data.SqlClient and Microsoft.Data.Sqlite leave
    /// <see cref="DbException.SqlState"/> null, so a deadlock on SQL Server returns false. After
    /// true, roll back; whether to run the whole operation again is the caller's decision.</para>
    /// </remarks>
    /// <param name="failure">The failure of the save or the statement.</param>
    /// <returns>True for a serialization failure or a deadlock on PostgreSQL.</returns>
    public static bool IsSerializationFailureOrDeadlock(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: "40001" or "40P01" })
                return true;
        }

        return false;
    }
}
