using System.Data.Common;
using Npgsql;

namespace Gloaming.Tests.Infrastructure;

// Npgsql puts the error for a cancelled command inside a cancellation with the caller's token. The
// other error reaches the caller bare: here of a trigger that caught the cancellation.
public sealed class CancelledNpgsql : CancelledDriver
{
    public override DbCommand CreateCommand() => new NpgsqlCommand();

    public override object? Scalar => null;

    protected override DbException CancelledCommand() =>
        Failure("canceling statement due to user request", PostgresErrorCodes.QueryCanceled);

    protected override DbException FailedCommand() =>
        Failure(
            "duplicate key value violates unique constraint",
            PostgresErrorCodes.UniqueViolation
        );

    private static PostgresException Failure(string message, string sqlState) =>
        new(message, "ERROR", "ERROR", sqlState);
}
