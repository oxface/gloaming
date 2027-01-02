using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.StorageVerification.SqlServer.Tests;

// The driver calls of each statement that comes before a table's description, on a connection without
// a server. It answers with one text and its name in another case, so the verification also creates
// the temporary table for that text and fills it.
public sealed class CancelledReadTests
{
    private static readonly CancelledSqlClient Driver = new();

    public static TheoryData<string, DriverCall> Calls { get; } =
        new()
        {
            { "SELECT compatibility_level", DriverCall.Scalar },
            { "SELECT definition", DriverCall.Reader },
            { "SELECT definition", DriverCall.Read },
            { "SELECT definition", DriverCall.Close },
            { "SELECT n.name, c.name", DriverCall.Reader },
            { "SELECT n.name, c.name", DriverCall.Read },
            { "SELECT n.name, c.name", DriverCall.Close },
            { "CREATE TABLE #gloaming_written", DriverCall.NonQuery },
            { "INSERT #gloaming_written", DriverCall.NonQuery },
        };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Statement_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string statement,
        DriverCall at
    )
    {
        var failure = Driver.Create("cancelled command");
        using var caller = new CancellationTokenSource();

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            VerifyAsync(statement, at, failure, caller, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Statement_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string statement,
        DriverCall at
    )
    {
        var failure = Driver.Create("failed command");

        var thrown = await Record.ExceptionAsync(() =>
            VerifyAsync(statement, at, failure, null, TestContext.Current.CancellationToken)
        );

        Assert.Same(failure, thrown);
    }

    private static async Task VerifyAsync(
        string statement,
        DriverCall at,
        Exception failure,
        CancellationTokenSource? caller,
        CancellationToken token
    )
    {
        await using var connection = new CancelledConnection(
            caller,
            at,
            failure,
            Driver,
            statement: statement,
            rows: text =>
                text.Contains("SELECT definition", StringComparison.Ordinal)
                    ?
                    [
                        ["([STATE]>(0))"],
                    ]
                : text.Contains("SELECT n.name, c.name", StringComparison.Ordinal)
                    ?
                    [
                        ["STATE", "state"],
                    ]
                : []
        );
        await new SqlServerTableVerification(
            "sample",
            "dbo",
            "sample",
            "CREATE TABLE #expected (state int NULL, CHECK (state > 0));",
            "#expected"
        ).FindDifferencesAsync(connection, token);
    }
}
