using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// SqlClient reports a command cancelled on the server in several ways, and the moment decides which.
// A connection without a server reports each of them, at each call that a store makes.
public sealed class CancelledDriverCallTests
{
    public static TheoryData<string, SqlClientCall, string> Calls
    {
        get
        {
            var calls = new TheoryData<string, SqlClientCall, string>();
            foreach (string failure in SqlClientCancellation.All)
            {
                calls.Add("acquire", SqlClientCall.Scalar, failure);
                calls.Add("acquire", SqlClientCall.Reader, failure);
                calls.Add("acquire", SqlClientCall.Read, failure);
                calls.Add("retain", SqlClientCall.NonQuery, failure);
            }

            return calls;
        }
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task Operation_CancelledDuringADriverCall_ThrowsTheCallersCancellation(
        string operation,
        SqlClientCall at,
        string reported
    )
    {
        var failure = SqlClientCancellation.Create(reported);
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledSqlConnection(caller, at, failure);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(connection, operation, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // A lock timeout or a missing right is a SqlException too, and the caller must see it.
    [Theory]
    [InlineData("acquire", SqlClientCall.Scalar)]
    [InlineData("acquire", SqlClientCall.Reader)]
    [InlineData("acquire", SqlClientCall.Read)]
    [InlineData("retain", SqlClientCall.NonQuery)]
    public async Task Operation_FailingAtADriverCallWithoutCancellation_ThrowsTheDriversException(
        string operation,
        SqlClientCall at
    )
    {
        var failure = SqlClientCancellation.Create("SqlException 3980");
        await using var connection = new CancelledSqlConnection(caller: null, at, failure);

        var thrown = await Record.ExceptionAsync(() =>
            RunAsync(connection, operation, TestContext.Current.CancellationToken)
        );

        Assert.Same(failure, thrown);
    }

    private static async Task RunAsync(
        CancelledSqlConnection connection,
        string operation,
        CancellationToken caller
    )
    {
        var receipts = new SqlServerCommandReceipts("app");
        var key = new CommandReceiptKey("tenant", "issue", Guid.NewGuid());
        var transaction = await connection.BeginTransactionAsync(
            TestContext.Current.CancellationToken
        );
        await (
            operation == "retain"
                ? receipts.RetainAsync(transaction, key, "input", new(1, "result"), caller)
                : receipts.AcquireAsync(transaction, key, "input", caller)
        );
    }
}
