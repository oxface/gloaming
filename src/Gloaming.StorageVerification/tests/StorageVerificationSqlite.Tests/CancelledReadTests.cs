using Gloaming.StorageVerification.Postgres.StorageAuthoring;
using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.StorageVerification.Sqlite.Tests;

// The driver calls of the reads that describe a table, on a connection without a database. A
// verification reads each table's description; the SQLite one reads the stored definitions before it,
// so there a call of that first read fails.
public sealed class CancelledReadTests
{
    private static readonly CancelledSqlite Driver = new();

    public static TheoryData<string, DriverCall> Calls { get; } =
        new()
        {
            { "description", DriverCall.Reader },
            { "description", DriverCall.Read },
            { "description", DriverCall.NextResult },
            { "description", DriverCall.ReadNextResult },
            { "description", DriverCall.Close },
            { "SQLite definitions", DriverCall.Reader },
            { "SQLite definitions", DriverCall.Read },
            { "SQLite definitions", DriverCall.Close },
        };

    public static TheoryData<string, DriverCall, string> CancelledCalls
    {
        get
        {
            var cancelled = new TheoryData<string, DriverCall, string>();
            foreach (string report in CancelledDriver.Reports)
            foreach (var (read, at) in Calls.Select(row => row.Data))
                cancelled.Add(read, at, report);

            return cancelled;
        }
    }

    [Theory]
    [MemberData(nameof(CancelledCalls))]
    public async Task Read_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string read,
        DriverCall at,
        string report
    )
    {
        var failure = Driver.Create(report);
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledConnection(caller, at, failure, Driver);

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Verification(read).FindDifferencesAsync(connection, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Read_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string read,
        DriverCall at
    )
    {
        var failure = Driver.Create("failed command");
        await using var connection = new CancelledConnection(caller: null, at, failure, Driver);

        var thrown = await Record.ExceptionAsync(() =>
            Verification(read)
                .FindDifferencesAsync(connection, TestContext.Current.CancellationToken)
        );

        Assert.Same(failure, thrown);
    }

    // The PostgreSQL one reads only what every database's does.
    private static TableVerification Verification(string read) =>
        read == "SQLite definitions"
            ? new SqliteTableVerification(
                "sample",
                "main",
                "orders",
                "CREATE TABLE temp.expected (id INTEGER);",
                "expected"
            )
            : new PostgresTableVerification(
                "sample",
                "sales",
                "orders",
                "CREATE TABLE pg_temp.expected (id integer);",
                "expected"
            );
}
