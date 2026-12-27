using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Gloaming.Messaging.Tests;

// The caller's open connection where the storage steps issue no SQL: passed around, never used.
internal sealed class UnusedConnection : DbConnection
{
    [AllowNull]
    public override string ConnectionString
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override string Database => throw new NotSupportedException();

    public override string DataSource => throw new NotSupportedException();

    public override string ServerVersion => throw new NotSupportedException();

    public override ConnectionState State => ConnectionState.Open;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close() => throw new NotSupportedException();

    public override void Open() => throw new NotSupportedException();

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}
