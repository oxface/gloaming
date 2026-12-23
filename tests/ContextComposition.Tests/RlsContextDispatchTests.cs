using System.Data;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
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
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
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
            new OutboxDispatchOptions(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1))
        );
}

// A consumer read view of the outbox that selects it for tenant row security. Storage never
// consults it; it only makes the context's model select an RLS table, so UseRls runs its setup.
internal sealed class OutboxView
{
    public Guid MessageId { get; set; }
    public string? TenantKey { get; set; }
}

internal sealed class TenantOutboxDatabase(DbContextOptions<TenantOutboxDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var outbox = modelBuilder.Entity<OutboxView>();
        outbox.ToTable(LaneOutbox.Table.Name, LaneOutbox.Table.Schema);
        outbox.HasKey(row => row.MessageId);
        outbox.Property(row => row.MessageId).HasColumnName("message_id");
        outbox.Property(row => row.TenantKey).HasColumnName("tenant_key");
        outbox.WithRlsPolicy(nameof(OutboxView.TenantKey));
        modelBuilder.HasRlsSetting(LaneOutbox.Setting);
    }
}

// One operation scope of the tenant context, tenantless when tenant is null.
internal sealed class TenantScope : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    internal TenantScope(string connection, RlsScope scope, string? tenant)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRowSecurity<TenantOutboxDatabase>(scope);
        services.AddDbContext<TenantOutboxDatabase>(
            (provider, options) =>
                options
                    .UseNpgsql(connection)
                    .UseRls<TenantOutboxDatabase>(provider)
                    .AddInterceptors(Transactions)
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(
                tenant is null ? TenantContext.Tenantless() : TenantContext.ForTenant(new(tenant))
            );
    }

    internal TenantOutboxDatabase Database =>
        _scope.ServiceProvider.GetRequiredService<TenantOutboxDatabase>();

    internal TransactionCounter Transactions { get; } = new();

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
