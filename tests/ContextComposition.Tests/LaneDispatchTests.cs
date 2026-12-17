using System.Data;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// The PostgreSQL outbox dispatcher on a row-security lane context (ADR 0050). The EF adapter
// opens the context's closed connection through EF, so the lane verifies the login before the
// dispatcher sends anything. The dispatcher then begins its own transactions with ADO.NET, so the
// lane's per-transaction check and every other EF transaction interceptor never run for them.
public sealed class LaneDispatchTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALoginWithoutTheExemptRoleFailsAtTheAdapterOpenBeforeAnyClaim()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var lane = new LaneScope(outbox.Runtime, outbox.Role);

        // The worker body: dispatch only on the connection the adapter opened.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.DispatchNextAsync(
                await lane.Database.OpenDispatchConnectionAsync(Token),
                Token
            )
        );

        Assert.Equal(
            $"RLS lane verification failed: login {outbox.RuntimeLogin} does not hold the privileges of exempt role {outbox.Role}. Connect the lane with a separate login that inherits only the exempt role's authority.",
            failure.Message
        );
        Assert.Equal(ConnectionState.Closed, lane.Database.Database.GetDbConnection().State);
        Assert.Empty(publisher.Published);
        AssertUnclaimed(await outbox.RowsAsync(Token));
    }

    [Fact]
    public async Task TheAdapterRefusesALaneContextWhoseConnectionIsAlreadyOpen()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var lane = new LaneScope(outbox.Lane, outbox.Role);
        // Opened and verified through EF before, so the adapter did not open it.
        await lane.Database.Database.OpenConnectionAsync(Token);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.DispatchNextAsync(
                await lane.Database.OpenDispatchConnectionAsync(Token),
                Token
            )
        );

        Assert.Equal(
            "Dispatch opens the context's closed connection; use a context without an open connection or a context, enlisted or ambient transaction.",
            failure.Message
        );
        // The refusal leaves the caller's connection as it was.
        Assert.Equal(ConnectionState.Open, lane.Database.Database.GetDbConnection().State);
        Assert.Empty(publisher.Published);
        AssertUnclaimed(await outbox.RowsAsync(Token));
    }

    [Fact]
    public async Task AVerifiedLaneLoginPublishesTheRowsOfEveryTenant()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        // Without the exempt role, tenant row security hides the other tenant's row.
        Assert.Equal(0, await outbox.RuntimeCountAsync(null, Token));
        Assert.Equal(1, await outbox.RuntimeCountAsync(LaneOutbox.Alpha, Token));
        Assert.Equal(1, await outbox.RuntimeCountAsync(LaneOutbox.Beta, Token));

        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var lane = new LaneScope(outbox.Lane, outbox.Role);
        var connection = await lane.Database.OpenDispatchConnectionAsync(Token);
        Assert.Same(lane.Database.Database.GetDbConnection(), connection);

        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
        );

        Assert.Equal(
            [
                (LaneOutbox.AlphaMessage, (string?)LaneOutbox.Alpha),
                (LaneOutbox.BetaMessage, LaneOutbox.Beta),
            ],
            publisher
                .Published.Select(message => (message.MessageId, message.TenantKey))
                .OrderBy(message => message.MessageId)
        );
        Assert.All(await outbox.RowsAsync(Token), row =>
            Assert.Equal((1L, false, true), (row.Attempts, row.Leased, row.Dispatched))
        );
    }

    // Documented limit: the lane verifies the login when the adapter opens the connection, not
    // for each dispatcher transaction. A login that loses its standing after that open keeps
    // dispatching on the verified connection until the connection closes.
    [Fact]
    public async Task DispatcherTransactionsSkipTheLaneTransactionCheckSoALoginChangedAfterTheOpenStillPublishes()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var lane = new LaneScope(outbox.Lane, outbox.Role);
        var connection = await lane.Database.OpenDispatchConnectionAsync(Token);

        // The lane refuses BYPASSRLS logins at each open and each transaction it begins.
        await outbox.AdminSqlAsync($"ALTER ROLE \"{outbox.LaneLogin}\" BYPASSRLS", Token);

        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(2, publisher.Published.Count);
        // No EF transaction interceptor saw the dispatcher's claim or completion transactions.
        Assert.Equal(0, lane.Transactions.Starting);

        // A transaction the lane begins on the same connection runs the check and is refused.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lane.Database.Database.BeginTransactionAsync(Token)
        );
        Assert.Equal(
            $"RLS lane verification failed: login {outbox.LaneLogin} has BYPASSRLS. Connect the lane with a separate login that inherits only the exempt role's authority.",
            failure.Message
        );
        Assert.Equal(1, lane.Transactions.Starting);
    }

    private static PostgresOutboxDispatcher<DispatchLane> Dispatcher(
        RecordingPublisher publisher
    ) =>
        new(
            LaneOutbox.Table,
            publisher,
            new OutboxDispatchOptions(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1))
        );

    private static void AssertUnclaimed(StoredRow[] rows)
    {
        Assert.Equal(
            [LaneOutbox.AlphaMessage, LaneOutbox.BetaMessage],
            rows.Select(row => row.MessageId)
        );
        Assert.All(rows, row =>
            Assert.Equal((0L, false, false), (row.Attempts, row.Leased, row.Dispatched))
        );
    }
}
