using System.Reflection;
using Microsoft.Data.SqlClient;

namespace Gloaming.Tests.Infrastructure;

// What SqlClient throws for a command that was cancelled on the server. The moment decides which, so
// a test on a server sees only one of them.
public static class SqlClientCancellation
{
    private const string Cancelled = "Operation cancelled by user.";

    public static IReadOnlyList<string> All { get; } =
    ["SqlException 0", "SqlException 3980", "InvalidOperationException", "no token"];

    public static Exception Create(string failure) =>
        failure switch
        {
            "SqlException 0" => SqlFailure(0, 11, Cancelled),
            "SqlException 3980" => SqlFailure(
                3980,
                16,
                "The request failed to run because the batch is aborted."
            ),
            "InvalidOperationException" => new InvalidOperationException(Cancelled),
            // A cancellation that does not say whose it is.
            "no token" => new TaskCanceledException(),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };

    // SqlClient has no public way to construct its exception.
    private static SqlException SqlFailure(int number, byte severity, string message)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var error = typeof(SqlError)
            .GetConstructor(
                Hidden,
                [
                    typeof(int),
                    typeof(byte),
                    typeof(byte),
                    typeof(string),
                    typeof(string),
                    typeof(string),
                    typeof(int),
                    typeof(Exception),
                ]
            )!
            .Invoke([number, (byte)0, severity, "server", message, "", 0, null]);
        var errors = typeof(SqlErrorCollection).GetConstructor(Hidden, [])!.Invoke([]);
        typeof(SqlErrorCollection)
            .GetMethod("Add", Hidden, [typeof(SqlError)])!
            .Invoke(errors, [error]);
        return (SqlException)
            typeof(SqlException)
                .GetMethod(
                    "CreateException",
                    BindingFlags.Static | BindingFlags.NonPublic,
                    [typeof(SqlErrorCollection), typeof(string)]
                )!
                .Invoke(null, [errors, "16.0"])!;
    }
}
