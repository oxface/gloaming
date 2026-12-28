using System.Data;
using System.Data.Common;

namespace Gloaming.AdoNet.Tests;

// An ended transaction has no connection and, as in SqlClient, no longer tells its isolation level.
internal sealed class FakeTransaction(DbConnection? connection, IsolationLevel isolationLevel)
    : DbTransaction
{
    public override IsolationLevel IsolationLevel =>
        connection is null ? throw new NotSupportedException("ended") : isolationLevel;

    protected override DbConnection? DbConnection => connection;

    public override void Commit() => throw new NotSupportedException();

    public override void Rollback() => throw new NotSupportedException();
}
