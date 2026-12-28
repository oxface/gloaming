using System.Data;
using System.Data.Common;
using Gloaming.StorageVerification.Postgres.StorageAuthoring;
using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Data.Sqlite;

namespace Gloaming.StorageVerification.Sqlite.Tests;

// The verification begins its own transaction with the caller's token. The three drivers answer a
// cancelled BEGIN with that token, so a connection whose BEGIN ends otherwise stands in for one that
// doesn't.
public sealed class CancelledBeginTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The PostgreSQL one begins with the step that every database without its own inherits, before it
    // sends a statement.
    public static TheoryData<string, string> Begins { get; } =
        new()
        {
            { "inherited", "another token" },
            { "inherited", "database error" },
            { "inherited", "database error before its task" },
            { "SQLite", "another token" },
            { "SQLite", "database error" },
            { "SQLite", "database error before its task" },
        };

    [Theory]
    [MemberData(nameof(Begins))]
    public async Task Begin_EndingOtherwiseAfterTheCallerCancelled_ThrowsTheCallersCancellation(
        string step,
        string report
    )
    {
        var failure = Failure(report);
        using var caller = new CancellationTokenSource();
        await using var connection = new FailingBegin(caller, failure)
        {
            BeforeItsTask = report == "database error before its task",
        };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Verification(step).FindDifferencesAsync(connection, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // The SQLite step takes a database error for the refusal of a second transaction, as Microsoft's
    // driver reports one that the caller began with SQL text.
    [Fact]
    public async Task Begin_FailingWithoutCancellation_KeepsItsReport()
    {
        var failure = Failure("database error");
        await using var connection = new FailingBegin(caller: null, failure);

        var inherited = await Record.ExceptionAsync(() =>
            Verification("inherited").FindDifferencesAsync(connection, Token)
        );
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Verification("SQLite").FindDifferencesAsync(connection, Token)
        );

        Assert.Same(failure, inherited);
        Assert.Same(failure, refusal.InnerException);
    }

    private static Exception Failure(string report) =>
        report == "another token"
            ? new OperationCanceledException(new CancellationToken(canceled: true))
            : new SqliteException("interrupted", 9);

    private static TableVerification Verification(string step) =>
        step == "SQLite"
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

    private sealed class FailingBegin(CancellationTokenSource? caller, Exception failure)
        : SqliteConnection
    {
        public bool BeforeItsTask { get; init; }

        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken
        )
        {
            caller?.Cancel();
            return BeforeItsTask ? throw failure : ValueTask.FromException<DbTransaction>(failure);
        }
    }
}
