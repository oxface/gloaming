using System.Data;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// The PostgreSQL outbox dispatcher on a tenant (UseRls) context, not a lane (ADR 0050). Tenant
// setup runs when EF begins a transaction, and at the open only under
// RlsScope.TransactionOrConnection. The dispatcher begins its transactions with ADO.NET, so under
// the default scope no tenant setup reaches it, and the deployed policies hide every row.
public sealed class RlsContextDispatchTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData(LaneOutbox.Alpha)]
    public async Task Dispatcher_WithTransactionRlsScope_GetsNoTenantSettingAndFindsNoWork(
        string? tenant
    )
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var operation = new TenantScope(outbox.Runtime, RlsScope.Transaction, tenant);

        var connection = await operation.Database.OpenDispatchConnectionAsync(Token);

        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Empty(publisher.Published);
        // No EF transaction began, so the interceptor's tenant setup never ran.
        Assert.Equal(0, operation.Transactions.Starting);
        await using (var setting = connection.CreateCommand())
        {
            setting.CommandText = $"SELECT current_setting('{LaneOutbox.Setting}', true)";
            Assert.Equal(DBNull.Value, await setting.ExecuteScalarAsync(Token));
        }

        Assert.All(await outbox.RowsAsync(Token), row =>
            Assert.Equal((0L, false, false), (row.Attempts, row.Leased, row.Dispatched))
        );

        // Control: a transaction EF begins on the same context runs the tenant setup.
        if (tenant is null)
        {
            await Assert.ThrowsAsync<TenantRequiredException>(() =>
                operation.Database.Database.BeginTransactionAsync(Token)
            );
        }
        else
        {
            await using var transaction = await operation.Database.Database.BeginTransactionAsync(
                Token
            );
            Assert.Equal(1, await operation.Database.Set<OutboxView>().CountAsync(Token));
        }
    }

    [Fact]
    public async Task TenantlessDispatchConnection_WithConnectionRlsScope_IsRejectedOnOpenAndLeftClosed()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await using var operation = new TenantScope(
            outbox.Runtime,
            RlsScope.TransactionOrConnection,
            tenant: null
        );

        await Assert.ThrowsAsync<TenantRequiredException>(() =>
            operation.Database.OpenDispatchConnectionAsync(Token)
        );

        Assert.Equal(ConnectionState.Closed, operation.Database.Database.GetDbConnection().State);
    }

    [Fact]
    public async Task Dispatcher_WithConnectionRlsScopeAndATenant_PublishesOnlyThatTenantsRows()
    {
        await using var outbox = await LaneOutbox.CreateAsync(postgres, Token);
        await outbox.EnqueueBothTenantsAsync(Token);
        var publisher = new RecordingPublisher();
        var dispatcher = Dispatcher(publisher);
        await using var operation = new TenantScope(
            outbox.Runtime,
            RlsScope.TransactionOrConnection,
            LaneOutbox.Alpha
        );

        var connection = await operation.Database.OpenDispatchConnectionAsync(Token);

        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            [LaneOutbox.AlphaMessage],
            publisher.Published.Select(message => message.MessageId)
        );
        Assert.Equal(0, operation.Transactions.Starting);
        Assert.Equal(
            [(1L, true), (0L, false)],
            (await outbox.RowsAsync(Token)).Select(row => (row.Attempts, row.Dispatched))
        );
    }

    private static PostgresOutboxDispatcher<TenantOutboxDatabase> Dispatcher(
        RecordingPublisher publisher
    ) =>
        new(
            LaneOutbox.Table,
            publisher,
            new OutboxDispatchOptions
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.FromSeconds(1),
            }
        );
}
