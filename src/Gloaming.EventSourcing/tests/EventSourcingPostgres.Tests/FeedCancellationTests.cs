using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class PostgresFeedCancellationTests : FeedCancellationBehaviour
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly PostgresFeedHarness _harness;

    public PostgresFeedCancellationTests(PostgreSqlFixture postgres)
        : this(new PostgresFeedHarness(postgres)) { }

    private PostgresFeedCancellationTests(PostgresFeedHarness harness)
        : base(harness) => _harness = harness;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The statements that only PostgreSQL can keep waiting by themselves: a lock on their own
    // table, which every earlier statement passes.
    [Theory]
    [InlineData("activate", "LOCK TABLE feed.projection_active IN ACCESS EXCLUSIVE MODE")]
    [InlineData("activate", "LOCK TABLE feed.feed_entries IN ACCESS EXCLUSIVE MODE")]
    [InlineData("activate", "LOCK TABLE feed.projection_active IN SHARE MODE")]
    [InlineData("project", "SELECT pg_advisory_xact_lock(918273646)")]
    [InlineData("run projection", "LOCK TABLE app.ledger_view IN EXCLUSIVE MODE")]
    public async Task Operation_CancelledWhileALaterStatementWaits_ThrowsOperationCanceled(
        string operation,
        string holdSql
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using (var services = _harness.Services(connection))
            await _harness
                .Runner(services)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);

        // An activation reaches its write only when nothing is left to project.
        if (operation != "activate")
            await _harness.LedgerAsync(connection, 2, 5);

        // The checkpoint's advance locks nothing that the statements before it don't, so a trigger
        // makes that one wait for the advisory lock.
        await _harness.SqlAsync(
            connection,
            """
            CREATE FUNCTION app.wait_for_holder() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock(918273646); RETURN NEW; END $$;
            CREATE TRIGGER wait_for_holder BEFORE UPDATE ON feed.projection_checkpoints
            FOR EACH ROW EXECUTE FUNCTION app.wait_for_holder()
            """
        );
        await using var holder = await _harness.OpenAsync(connection);
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = holding;
            hold.CommandText = holdSql;
            await hold.ExecuteNonQueryAsync(Token);
        }

        await using var waiter = await _harness.OpenAsync(connection);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.StartsWith("run", StringComparison.Ordinal)
                ? RunOnRunnerAsync(connection, waiter, operation, caller)
                : RunOnFeedAsync(connection, waiter, operation, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
}
