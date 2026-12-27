using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Gloaming.Tests.Infrastructure;

// SQLite's errors for a statement that was interrupted and for one that met another writer.
public sealed class CancelledSqlite : CancelledDriver
{
    public override DbCommand CreateCommand() => new SqliteCommand();

    public override object? Scalar => null;

    protected override DbException CancelledCommand() => new SqliteException("interrupted", 9);

    protected override DbException FailedCommand() => new SqliteException("database is locked", 5);
}
