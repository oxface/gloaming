using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

public sealed class SqlServerReceiptCancellationTests : ReceiptCancellationBehaviour
{
    private readonly SqlServerHarness _harness;

    public SqlServerReceiptCancellationTests(SqlServerFixture sqlServer)
        : this(new SqlServerHarness(sqlServer, readCommittedSnapshot: false)) { }

    private SqlServerReceiptCancellationTests(SqlServerHarness harness)
        : base(harness) => _harness = harness;

    [Fact]
    public Task Acquire_CancelledWhileItWaitsForTheKeysLock_ThrowsTheCallersCancellation() =>
        CancelledWhileWaitingAsync("lock");

    // SqlClient itself throws a cancellation without the caller's token here.
    [Theory]
    [InlineData("acquire")]
    [InlineData("retain")]
    [InlineData("verify")]
    public async Task Operation_WithACancelledToken_ThrowsTheCallersCancellation(string operation)
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        await using var connection = await _harness.OpenAsync(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync(connection, operation, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected override Task WaitForBlockedSessionAsync(CancellationToken cancellationToken) =>
        SqlServerSessions.WaitForBlockedAsync(
            _harness.ConnectionString,
            cancellationToken: cancellationToken
        );

    protected override string LockTableSql =>
        $"ALTER TABLE {_harness.ReceiptTable} SET (LOCK_ESCALATION = TABLE)";
}
