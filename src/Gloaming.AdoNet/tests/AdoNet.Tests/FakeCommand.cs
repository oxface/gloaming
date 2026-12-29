using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Gloaming.AdoNet.Tests;

// A command whose reader the test gives, and which otherwise answers with these constants.
internal sealed class FakeCommand(FakeReader reader) : DbCommand
{
    [AllowNull]
    public override string CommandText { get; set; } = "";
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection { get; set; }
    protected override DbParameterCollection DbParameterCollection =>
        throw new NotSupportedException();
    protected override DbTransaction? DbTransaction { get; set; }

    // Set to fail the execution, before the driver has returned its task or in it.
    public Exception? ExecutionFailure { get; init; }
    public bool FailsInItsTask { get; init; }

    // Runs when an execution starts, with its token.
    public Action<CancellationToken>? OnExecution { get; init; }

    public const int Changed = 3;
    public const string Scalar = "value";

    public override void Cancel() { }

    public override int ExecuteNonQuery() => throw new NotSupportedException();

    public override object? ExecuteScalar() => throw new NotSupportedException();

    public override void Prepare() { }

    protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        throw new NotSupportedException();

    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) =>
        AnswerAsync(Changed, cancellationToken);

    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) =>
        AnswerAsync<object?>(Scalar, cancellationToken);

    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior,
        CancellationToken cancellationToken
    ) => AnswerAsync<DbDataReader>(reader, cancellationToken);

    private Task<T> AnswerAsync<T>(T answer, CancellationToken cancellationToken)
    {
        OnExecution?.Invoke(cancellationToken);
        if (ExecutionFailure is null)
            return Task.FromResult(answer);

        return FailsInItsTask ? Task.FromException<T>(ExecutionFailure) : throw ExecutionFailure;
    }
}
