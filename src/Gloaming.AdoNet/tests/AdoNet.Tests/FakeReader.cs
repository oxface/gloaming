using System.Collections;
using System.Data.Common;

namespace Gloaming.AdoNet.Tests;

// Returns the given result sets one after another.
internal sealed class FakeReader(params FakeSet[] sets) : DbDataReader
{
    private int _set;
    private int _row = -1;

    public int RowsRead { get; private set; }
    public bool IsDisposed { get; private set; }

    // Thrown by the read that finds no further row, or no further set.
    public Exception? FailureAtTheEndOfARowRead { get; init; }
    public Exception? FailureAtTheEndOfTheSets { get; init; }

    // Thrown by every row read, before it returns its task or in it.
    public Exception? ReadFailure { get; init; }
    public bool ReadFailsInItsTask { get; init; }

    // Runs when a row read, or the step to the next set, starts, with its token.
    public Action<CancellationToken>? OnRead { get; init; }

    // Thrown by the disposal, before it returns its task or in it.
    public Exception? DisposalFailure { get; init; }
    public bool DisposalFailsInItsTask { get; init; }

    // Runs when the disposal starts.
    public Action? OnDisposal { get; init; }

    private FakeSet? Current => _set < sets.Length ? sets[_set] : null;

    public override int FieldCount =>
        Current is null ? 0
        : Current.Rows.Length > 0 ? Current.Rows[0].Length
        : 1;

    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        OnRead?.Invoke(cancellationToken);
        if (ReadFailure is not null)
            return ReadFailsInItsTask ? Task.FromException<bool>(ReadFailure) : throw ReadFailure;

        _row++;
        if (_row < (Current?.Rows.Length ?? 0))
        {
            RowsRead++;
            return Task.FromResult(true);
        }

        return FailureAtTheEndOfARowRead is null
            ? Task.FromResult(false)
            : Task.FromException<bool>(FailureAtTheEndOfARowRead);
    }

    public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        OnRead?.Invoke(cancellationToken);
        _set++;
        _row = -1;
        if (Current is not null)
            return Task.FromResult(true);

        return FailureAtTheEndOfTheSets is null
            ? Task.FromResult(false)
            : Task.FromException<bool>(FailureAtTheEndOfTheSets);
    }

    public override ValueTask DisposeAsync()
    {
        var disposed = base.DisposeAsync();
        IsDisposed = true;
        OnDisposal?.Invoke();
        if (DisposalFailure is null)
            return disposed;

        return DisposalFailsInItsTask
            ? ValueTask.FromException(DisposalFailure)
            : throw DisposalFailure;
    }

    public override object GetValue(int ordinal)
    {
        object value = Current!.Rows[_row][ordinal];
        return value is Exception unreadable ? throw unreadable : value;
    }

    public override int GetValues(object[] values)
    {
        for (int ordinal = 0; ordinal < FieldCount; ordinal++)
            values[ordinal] = GetValue(ordinal);

        return FieldCount;
    }

    public override string GetName(int ordinal) =>
        ordinal == 0 ? Current!.FirstColumn : $"column{ordinal}";

    public override string GetString(int ordinal) => (string)GetValue(ordinal);

    public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => throw new NotSupportedException();
    public override int Depth => 0;
    public override bool HasRows => throw new NotSupportedException();
    public override bool IsClosed => IsDisposed;
    public override int RecordsAffected => -1;

    public override bool Read() => throw new NotSupportedException();

    public override bool NextResult() => throw new NotSupportedException();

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

    public override long GetInt64(int ordinal) => throw new NotSupportedException();

    public override int GetOrdinal(string name) => throw new NotSupportedException();

    public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
}
