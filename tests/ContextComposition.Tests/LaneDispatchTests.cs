using System.Data;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// The PostgreSQL outbox dispatcher on a row-security lane context (ADR 0041, ADR 0050). The lane
// is an ordinary context on the lane login; the exempt policy is its only authority, and the
// host certifies that login at deployment with TenantRowSecurityInventory.VerifyLaneAsync.
public sealed class LaneDispatchTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Nothing checks the login at runtime, so a relay bound to a login without the exempt role
    // idles: tenant row security hides every row and each call returns NoWork. The deployment
    // check is what catches it.
    [Fact]
    public async Task RuntimeLogin_BoundToALane_FailsLaneVerificationAndItsDispatcherFindsNoWork()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(outbox.Runtime, outbox.Role, Token)
        );
        Assert.Equal(
            $"PostgreSQL row security lane verification failed:\n- role {outbox.RuntimeLogin}: does not hold the privileges of exempt role {outbox.Role}; grant the role to the lane login with INHERIT.",
            failure.Message
        );

        var publisher = new RecordingPublisher();
        await using var lane = new LaneScope(outbox.Runtime);
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await Dispatcher(publisher)
                .DispatchNextAsync(await lane.Database.OpenDispatchConnectionAsync(Token), Token)
        );
        Assert.Empty(publisher.Published);
        AssertUnclaimed(await outbox.RowsAsync(Token));
    }

    [Fact]
    public async Task CallerOpenedConnection_OnALaneContext_IsRejectedForDispatchAndLeftOpen()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var lane = new LaneScope(outbox.Lane);
        // Opened through EF before, so the adapter did not open it.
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
    public async Task Dispatcher_OnAVerifiedLaneLogin_PublishesTheRowsOfBothTenants()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        // Without the exempt role, tenant row security hides the other tenant's row.
        Assert.Equal(0, await outbox.RuntimeCountAsync(null, Token));
        Assert.Equal(1, await outbox.RuntimeCountAsync(LaneOutbox.Alpha, Token));
        Assert.Equal(1, await outbox.RuntimeCountAsync(LaneOutbox.Beta, Token));
        await TenantRowSecurityInventory.VerifyLaneAsync(outbox.Lane, outbox.Role, Token);

        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var lane = new LaneScope(outbox.Lane);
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
