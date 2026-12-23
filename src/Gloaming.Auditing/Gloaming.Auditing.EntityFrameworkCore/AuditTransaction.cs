using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Auditing.EntityFrameworkCore;

// The transaction an audit is staged and saved in.
internal static class AuditTransaction
{
    // The context's current transaction while its native transaction is active, or null. EF's
    // wrapper stays current when the native transaction is committed, rolled back or disposed
    // underneath it, or its connection closes. Npgsql then refuses the isolation level with
    // InvalidOperationException or, once disposed, ObjectDisposedException, which derives from it;
    // Npgsql after a close, SqlClient and Microsoft.Data.Sqlite return no connection.
    internal static IDbContextTransaction? Current(DbContext database)
    {
        if (
            database.Database.CurrentTransaction is not { } current
            || current is not IInfrastructure<DbTransaction> { Instance: { } native }
        )
            return null;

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
