using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// A page read and a projection turn cancelled while their statement waits on the server.
public sealed class PostgresFeedCancellationTests(PostgreSqlFixture postgres)
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly PostgresFeedHarness _harness = new(postgres);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("read", "feed_entries")]
    [InlineData("project", "projection_checkpoints")]
    [InlineData("project", "feed_entries")]
    public async Task Operation_CancelledWhileItsStatementWaits_ThrowsOperationCanceled(
        string operation,
        string table
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var holder = await _harness.OpenAsync(connection);
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = holding;
            hold.CommandText = $"LOCK TABLE {_harness.FeedTable(table)} IN ACCESS EXCLUSIVE MODE";
            await hold.ExecuteNonQueryAsync(Token);
        }

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = RunAsync(connection, operation, caller.Token);
        await PostgreSqlSessions.WaitForBlockedAsync(connection, cancellationToken: Token);
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    private async Task RunAsync(string connection, string operation, CancellationToken caller)
    {
        if (operation == "read")
        {
            await using var session = await _harness.OpenAsync(connection);
            await _harness.Feed.ReadAsync(session, null, _harness.Start, Limits, caller);
            return;
        }

        await using var services = _harness.Services(connection);
        await _harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, Limits, caller);
    }
}
