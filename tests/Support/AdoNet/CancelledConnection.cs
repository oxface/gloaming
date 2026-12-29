using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Gloaming.Tests.Infrastructure;

// An open connection without a server. At the chosen call it cancels the caller's token and throws the
// failure, as a driver does for a command cancelled on the server; every call before it succeeds.
// Without a caller the call only fails, as for a real database error. With a failure to close, a reader
// that met the failure can't be closed either. With a statement, only a command whose text contains it
// fails. The rows are those of a command's first result set, by its text; without them it has none.
// The call throws in its task, or with beforeItsTask before it returns one; a nonquery and the disposal of
// a reader always throw in theirs.
public sealed class CancelledConnection(
    CancellationTokenSource? caller,
    DriverCall at,
    Exception failure,
    CancelledDriver driver,
    Exception? closeFailure = null,
    string statement = "",
    Func<string, string[][]>? rows = null,
    bool beforeItsTask = false
) : DbConnection
{
    private bool _failed;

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

    protected override DbCommand CreateDbCommand() => new Command(this, driver);

    private Exception? CloseFailure => closeFailure;

    private string[][] Rows(string text) => rows?.Invoke(text) ?? [];

    private Task<T> CallAsync<T>(DriverCall call, T result, string text = "")
    {
        if (call != at || !text.Contains(statement, StringComparison.Ordinal))
            return Task.FromResult(result);

        _failed = true;
        caller?.Cancel();

        return beforeItsTask ? throw failure : FailAsync();

        async Task<T> FailAsync()
        {
            await Task.Yield();
            throw failure;
        }
    }

    private sealed class Transaction(CancelledConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override Task SaveAsync(
            string savepointName,
            CancellationToken cancellationToken = default
        ) => connection.CallAsync(DriverCall.Savepoint, true);

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();
    }

    private sealed class Command(CancelledConnection connection, CancelledDriver driver) : DbCommand
    {
        private readonly DbCommand _parameters = driver.CreateCommand();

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
            CommandText == "SELECT @@TRANCOUNT"
                ? connection.CallAsync<object?>(DriverCall.TransactionCheck, 0, CommandText)
                : connection.CallAsync(DriverCall.Scalar, driver.Scalar, CommandText);

        public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            int rows = await connection.CallAsync(DriverCall.NonQuery, 0, CommandText);

            // A command that selects nothing answers through its output parameters.
            foreach (DbParameter parameter in DbParameterCollection)
                if (parameter.Direction == ParameterDirection.Output)
                    parameter.Value = driver.Scalar;

            return rows;
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior,
            CancellationToken cancellationToken
        ) =>
            connection.CallAsync<DbDataReader>(
                DriverCall.Reader,
                new Reader(connection, CommandText),
                CommandText
            );

        public override void Cancel() => throw new NotSupportedException();

        public override int ExecuteNonQuery() => throw new NotSupportedException();

        public override object? ExecuteScalar() => throw new NotSupportedException();

        public override void Prepare() => throw new NotSupportedException();

        protected override DbParameter CreateDbParameter() => _parameters.CreateParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _parameters.Dispose();
            base.Dispose(disposing);
        }
    }

    // Has two result sets, the second one without rows.
    private sealed class Reader(CancelledConnection connection, string text) : DbDataReader
    {
        private readonly string[][] _rows = connection.Rows(text);
        private int _row = -1;
        private DriverCall _read = DriverCall.Read;

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) =>
            connection.CallAsync(_read, ++_row < _rows.Length, text);

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
        {
            bool second = _read == DriverCall.Read;
            _read = DriverCall.ReadNextResult;
            _row = _rows.Length;
            return connection.CallAsync(DriverCall.NextResult, second, text);
        }

        public override void Close() { }

        public override async ValueTask DisposeAsync()
        {
            if (connection is { _failed: true, CloseFailure: { } closeFailure })
                throw closeFailure;

            await connection.CallAsync(DriverCall.Close, true, text);
            await base.DisposeAsync();
        }

        public override int Depth => throw new NotSupportedException();

        // No set has a column that a command could look for.
        public override int FieldCount => 0;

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

        public override string GetString(int ordinal) => _rows[_row][ordinal];

        public override object GetValue(int ordinal) => throw new NotSupportedException();

        public override int GetValues(object[] values) => throw new NotSupportedException();

        public override bool IsDBNull(int ordinal) => false;

        public override bool NextResult() => throw new NotSupportedException();

        public override bool Read() => throw new NotSupportedException();
    }
}
