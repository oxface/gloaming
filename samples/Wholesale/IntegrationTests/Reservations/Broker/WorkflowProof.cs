using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RabbitMQ.Client;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

internal sealed class WorkflowProof(
    ServiceProvider services,
    WorkflowBroker broker,
    string salesConnection,
    string inventoryConnection,
    string brokerConnection,
    string queuePrefix
) : IAsyncDisposable
{
    internal const string Alpha = "wholesale-alpha";
    internal const string Beta = "wholesale-beta";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal ServiceProvider Services => services;
    internal WorkflowBroker Broker => broker;

    // The databases' owner, for setup and test observation only.
    internal string SalesConnection => salesConnection;
    internal string InventoryConnection => inventoryConnection;

    // The worker's restricted logins, which every non-setup child host runs on.
    internal string SalesLogin { get; } = TestLogins.New(salesConnection, "workflow_sales_");
    internal string InventoryLogin { get; } =
        TestLogins.New(inventoryConnection, "workflow_inventory_");

    internal Dictionary<string, string> Environment =>
        DemoOrganizations.Admit(
            new()
            {
                ["ConnectionStrings__Sales"] = SalesLogin,
                ["ConnectionStrings__Inventory"] = InventoryLogin,
                ["ConnectionStrings__RabbitMq"] = brokerConnection,
                ["QueuePrefix"] = queuePrefix,
            }
        );

    internal Dictionary<string, string> SetupEnvironment
    {
        get
        {
            var environment = Environment;
            environment["ConnectionStrings__SalesSetup"] = salesConnection;
            environment["ConnectionStrings__InventorySetup"] = inventoryConnection;
            return environment;
        }
    }

    // Without setUp, the databases and queues stay empty for the worker's own --role setup.
    internal static async Task<WorkflowProof> CreateAsync(
        PostgreSqlFixture postgres,
        RabbitMqFixture rabbit,
        CancellationToken token,
        bool setUp = true
    )
    {
        string sales = await postgres.CreateDatabaseAsync(token);
        string inventory = await postgres.CreateDatabaseAsync(token);
        string prefix = "proof." + Guid.NewGuid().ToString("N");
        var broker = await WorkflowBroker.OpenAsync(rabbit.ConnectionString, prefix, token);
        var services = new ServiceCollection();
        RecordedFailures.Install(services);
        services.AddSalesDatabase(sales);
        services.AddWorkflowDemo(inventory, DemoOrganizations.Admitted());
        services.AddScoped<StockPositionHistoryReader>();
        services.AddSingleton(broker);
        services.AddPostgresOutboxDispatcher<SalesDbContext, SalesCommandPublisher>(
            SalesDbContext.Outbox,
            new(TimeSpan.FromSeconds(1), TimeSpan.Zero)
        );
        services.AddPostgresOutboxDispatcher<InventoryDbContext, InventoryReplyPublisher>(
            InventoryDbContext.Outbox,
            new(TimeSpan.FromSeconds(1), TimeSpan.Zero)
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        var proof = new WorkflowProof(
            provider,
            broker,
            sales,
            inventory,
            rabbit.ConnectionString,
            prefix
        );
        try
        {
            if (!setUp)
                return proof;

            await using (var setup = provider.CreateAsyncScope())
            {
                await setup
                    .ServiceProvider.GetRequiredService<SalesDbContext>()
                    .Database.MigrateAsync(token);
                await setup
                    .ServiceProvider.GetRequiredService<InventoryDbContext>()
                    .Database.MigrateAsync(token);
            }

            await broker.SetupAsync(token);
            await WorkerLogins.CreateSalesAsync(sales, proof.SalesLogin, token);
            await WorkerLogins.CreateInventoryAsync(inventory, proof.InventoryLogin, token);
            return proof;
        }
        catch
        {
            await proof.DisposeAsync();
            throw;
        }
    }

    internal AsyncServiceScope Scope(string owner = Alpha, bool actor = false)
    {
        var scope = services.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(owner)));
        if (actor)
            scope
                .ServiceProvider.GetRequiredService<IActorContextInitializer>()
                .Initialize(new ActorContext(Actor.System(new ActorId("sales.proof"))));

        return scope;
    }

    internal async Task<Guid> SeedAsync(CancellationToken token, string owner = Alpha)
    {
        Guid stock = Guid.NewGuid();
        await using (var scope = Scope(owner))
        {
            var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            Assert.IsType<StockPositionChangeResult.Changed>(
                await scope
                    .ServiceProvider.GetRequiredService<IStockPositionCommands>()
                    .OpenAsync(new(stock, Guid.NewGuid(), Guid.NewGuid(), "EA"), token)
            );
            await database.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }

        await using (var scope = Scope(owner))
        {
            var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            Assert.IsType<StockPositionChangeResult.Changed>(
                await scope
                    .ServiceProvider.GetRequiredService<IStockPositionCommands>()
                    .ReceiveAsync(new(stock, 1, [new StockReceipt(5)]), token)
            );
            await database.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }

        return stock;
    }

    internal async Task<InboxProcessingResult> ProcessAsync<TDatabase>(
        string subscription,
        CancellationToken token
    )
        where TDatabase : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.ProcessNextAsync<TDatabase>(subscription, token);
    }

    internal async Task<OutboxDispatchResult> DispatchAsync<TDatabase>(CancellationToken token)
        where TDatabase : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.DispatchNextAsync<TDatabase>(token);
    }

    internal static async Task SqlAsync(string database, string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    internal static async Task<long> CountAsync(
        string database,
        string sql,
        CancellationToken token
    )
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    internal static async Task EventuallyAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition())
            await Task.Delay(50, token);
    }

    internal async Task DeleteQueuesAsync(CancellationToken token)
    {
        await using var connection = await new ConnectionFactory
        {
            Uri = new Uri(brokerConnection),
        }.CreateConnectionAsync(token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        foreach (
            string route in new[]
            {
                "inventory.reserve-stock",
                "inventory.release-reservation",
                "inventory.reservation-outcomes",
            }
        )
            await channel.QueueDeleteAsync(queuePrefix + "." + route, cancellationToken: token);
    }

    public async ValueTask DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await DeleteQueuesAsync(cleanup.Token);
        }
        finally
        {
            await services.DisposeAsync();
            await broker.DisposeAsync();
        }
    }
}
