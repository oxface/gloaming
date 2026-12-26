using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;

namespace Gloaming.Tests.Infrastructure;

// The driver's call that CancelledSqlConnection cancels. Transaction check is the query for
// @@TRANCOUNT, which precedes a transaction of the library's own.
public enum SqlClientCall
{
    TransactionCheck,
    Scalar,
    NonQuery,
    Reader,
    Read,
    NextResult,
    ReadNextResult,
}

// An open connection without a server. At the chosen call it cancels the caller's token and throws the
// failure, as SqlClient does for a command cancelled on the server; every call before it succeeds.
// Without a caller the call only fails, as for a real database error.
public sealed class CancelledSqlConnection(
    CancellationTokenSource? caller,
    SqlClientCall at,
    Exception failure
) : DbConnection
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
        new Transaction(this);

    protected override DbCommand CreateDbCommand() => new Command(this);

    private async Task<T> CallAsync<T>(SqlClientCall call, T result)
    {
        if (call != at)
            return result;

        if (caller is not null)
            await caller.CancelAsync();
        throw failure;
    }

    private sealed class Transaction(CancelledSqlConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }

    private sealed class Command(CancelledSqlConnection connection) : DbCommand
    {
        private readonly SqlCommand _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; } = connection;

        protected override DbParameterCollection DbParameterCollection => _parameters.Parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) =>
            connection.CallAsync<object?>(
                CommandText == "SELECT @@TRANCOUNT"
                    ? SqlClientCall.TransactionCheck
                    : SqlClientCall.Scalar,
                0
            );

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
            connection.CallAsync(SqlClientCall.NonQuery, 0);

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        ) => connection.CallAsync<DbDataReader>(SqlClientCall.Reader, new Reader(connection));

        public override void Cancel() => throw new NotSupportedException();

        public override int ExecuteNonQuery() => throw new NotSupportedException();

        public override object? ExecuteScalar() => throw new NotSupportedException();

        public override void Prepare() => throw new NotSupportedException();

        protected override DbParameter CreateDbParameter() => new SqlParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _parameters.Dispose();
            base.Dispose(disposing);
        }
    }

    // Has two result sets without rows.
    private sealed class Reader(CancelledSqlConnection connection) : DbDataReader
    {
        private SqlClientCall _read = SqlClientCall.Read;

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) =>
            connection.CallAsync(_read, false);

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
        {
            _read = SqlClientCall.ReadNextResult;
            return connection.CallAsync(SqlClientCall.NextResult, true);
        }

        public override void Close() { }

        public override int Depth => throw new NotSupportedException();

        public override int FieldCount => throw new NotSupportedException();

        public override bool HasRows => throw new NotSupportedException();

        public override bool IsClosed => throw new NotSupportedException();

        public override int RecordsAffected => throw new NotSupportedException();

        public override object this[int ordinal] => throw new NotSupportedException();

        public override object this[string name] => throw new NotSupportedException();

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();

        public override byte GetByte(int ordinal) => throw new NotSupportedException();

        public override long GetBytes(
            int ordinal,
            long offset,
            byte[]? buffer,
            int index,
            int length
        ) => throw new NotSupportedException();

        public override char GetChar(int ordinal) => throw new NotSupportedException();

        public override long GetChars(
            int ordinal,
            long offset,
            char[]? buffer,
            int index,
            int length
        ) => throw new NotSupportedException();

        public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();

        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

        public override double GetDouble(int ordinal) => throw new NotSupportedException();

        public override IEnumerator GetEnumerator() => throw new NotSupportedException();

        public override Type GetFieldType(int ordinal) => throw new NotSupportedException();

        public override float GetFloat(int ordinal) => throw new NotSupportedException();

        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

        public override short GetInt16(int ordinal) => throw new NotSupportedException();

        public override int GetInt32(int ordinal) => throw new NotSupportedException();

        public override long GetInt64(int ordinal) => throw new NotSupportedException();

        public override string GetName(int ordinal) => throw new NotSupportedException();

        public override int GetOrdinal(string name) => throw new NotSupportedException();

        public override string GetString(int ordinal) => throw new NotSupportedException();

        public override object GetValue(int ordinal) => throw new NotSupportedException();

        public override int GetValues(object[] values) => throw new NotSupportedException();

        public override bool IsDBNull(int ordinal) => throw new NotSupportedException();

        public override bool NextResult() => throw new NotSupportedException();

        public override bool Read() => throw new NotSupportedException();
    }
}
