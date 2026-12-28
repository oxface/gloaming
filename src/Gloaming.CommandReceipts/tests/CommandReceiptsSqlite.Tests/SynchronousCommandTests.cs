using Gloaming.CommandReceipts.Sqlite;
using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

public sealed class SynchronousCommandTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receipt_WhenCommandCancelsBeforeReturningATask_ReportsTheCallersToken(
        bool retain
    )
    {
        using var caller = new CancellationTokenSource();
        var failure = new SqliteException("Interrupted", 9);
        await using var connection = new Connection();
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = connection.BeginTransaction();
        var receipts = new SqliteCommandReceipts("main");
        var key = new CommandReceiptKey("tenant", "issue", Guid.NewGuid());
        connection.Next = new Command(caller, failure) { Connection = connection };

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            retain
                ? receipts.RetainAsync(transaction, key, "input", new(1, "result"), caller.Token)
                : receipts.AcquireAsync(transaction, key, "input", caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    private sealed class Connection() : SqliteConnection("Data Source=:memory:")
    {
        public SqliteCommand? Next { get; set; }

        public override SqliteCommand CreateCommand()
        {
            var command = Next;
            Next = null;
            return command ?? base.CreateCommand();
        }
    }

    private sealed class Command(CancellationTokenSource caller, SqliteException failure)
        : SqliteCommand
    {
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            caller.Cancel();
            throw failure;
        }
    }
}
