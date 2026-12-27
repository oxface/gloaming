using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Gloaming.Tests.Infrastructure;

// The lock procedure answers 0 when it granted the lock at once.
public sealed class CancelledSqlClient : CancelledDriver
{
    public override DbCommand CreateCommand() => new SqlCommand();

    public override object? Scalar => 0;

    protected override DbException CancelledCommand() =>
        (DbException)SqlClientCancellation.Create("SqlException 0");

    protected override DbException FailedCommand() =>
        (DbException)SqlClientCancellation.Create("SqlException 3980");
}
