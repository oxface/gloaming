using System.Data;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// What SQL Server sends after the first row of a read that expects one row. The disposal of a
// SqlClient reader receives the rest too, but drops every SqlException in it, so a read that
// stopped at its first row would return that row although its statement failed. The inbox is a view
// here, which has its row a thousand times and then what each case makes of it.
public sealed class RowsAfterTheFirstTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const string View = "inbox_rows";

    [Fact]
    public async Task Read_WhoseStatementFailsAfterItsFirstRow_ThrowsTheDriversException()
    {
        var message = await DeadLetterAsync();
        await CreateViewAsync("WHERE 1 / (inbox.failure_count - 1) > 0");
        await using var transaction = await Harness.BeginAsync();

        var failure = await Assert.ThrowsAsync<SqlException>(() =>
            GetAsync((SqlTransaction)transaction.Transaction, message, Token)
        );

        // Divide by zero.
        Assert.Equal(8134, failure.Number);
    }

    // The last row waits for the gate's row, and the session ends there. A lock on the whole gate
    // would stop the statement before its first row. SqlClient reports the closed connection before
    // it throws, which is when the caller cancels.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_WhoseSessionEndsAfterItsFirstRow_ThrowsTheFailureOfTheRead(
        bool cancelled
    )
    {
        var message = await DeadLetterAsync();
        await ExecuteAsync("CREATE TABLE billing.gate (id int)");
        await CreateViewAsync("CROSS JOIN billing.gate WITH (READCOMMITTEDLOCK)");
        await using var gate = await Harness.BeginAsync();
        await ExecuteAsync("INSERT INTO billing.gate (id) VALUES (1)", gate.Transaction);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var session = await Harness.OpenAsync();
        await using var transaction = (SqlTransaction)
            await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token);
        if (cancelled)
            session.StateChange += (_, _) => caller.Cancel();

        var read = GetAsync(transaction, message, caller.Token);
        await Harness.WaitForBlockedSessionAsync(session.ServerProcessId);
        await ExecuteAsync($"KILL {session.ServerProcessId}");
        var thrown = await Record.ExceptionAsync(() =>
            read.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );

        if (cancelled)
            Assert.Equal(
                caller.Token,
                Assert.IsType<OperationCanceledException>(thrown).CancellationToken
            );
        var error = Assert.IsType<SqlException>(cancelled ? thrown!.InnerException : thrown);
        Assert.Equal(596, error.Number);
    }

    private static Task<InboxDeadLetter?> GetAsync(
        SqlTransaction transaction,
        IncomingMessage message,
        CancellationToken cancellationToken
    ) =>
        new SqlServerInboxDeadLetters<Billing>(new("billing", View)).GetAsync(
            transaction,
            Subscription,
            message.ProducerKey,
            message.MessageId,
            cancellationToken
        );

    private async Task<IncomingMessage> DeadLetterAsync()
    {
        var message = Incoming();
        await ReceiveAsync(message);
        await Harness.SetAsync(
            Harness.InboxTable,
            message.MessageId,
            """
            dead_lettered_at = SYSDATETIMEOFFSET(), last_failed_at = SYSDATETIMEOFFSET(),
            failure_count = 1, failures_since_redrive = 1, last_failure_code = N'refused'
            """
        );
        return message;
    }

    // The copies fill many packets, so the server sends the first row before it comes to the last
    // one.
    private Task CreateViewAsync(string last) =>
        ExecuteAsync(
            $"""
            CREATE VIEW billing.{View} AS
            SELECT inbox.* FROM billing.inbox
                CROSS JOIN (SELECT TOP (1000) object_id AS id FROM sys.all_columns) AS copies
            UNION ALL SELECT inbox.* FROM billing.inbox {last}
            """
        );
}
