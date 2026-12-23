using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.ServiceDefaults;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

internal static class BrokerHost
{
    private static readonly string[] SalesRoutes =
    [
        "inventory.reserve-stock",
        "inventory.release-reservation",
    ];

    internal static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        string role = builder.Configuration["role"] ?? "run";
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var admitted = AdmittedOrganizationsConfiguration.Read(builder.Configuration);
        string sales = Required("ConnectionStrings:Sales");
        string inventory = Required("ConnectionStrings:Inventory");
        if (role == "setup")
        {
            // Of the workflow roles, only finite setup holds the table owners' connections. It
            // migrates with them and creates the restricted logins the other workflow roles run on.
            string salesSetup = Required("ConnectionStrings:SalesSetup");
            string inventorySetup = Required("ConnectionStrings:InventorySetup");
            builder.Services.AddSalesDatabase(salesSetup);
            builder.Services.AddWorkflowDemo(inventorySetup, admitted);
            await using var setupBroker = await WorkflowBroker.OpenAsync(
                Required("ConnectionStrings:RabbitMq"),
                builder.Configuration["QueuePrefix"] ?? "wf1",
                startup.Token
            );
            builder.Services.AddSingleton(setupBroker);
            using var setup = builder.Build();
            await using (var scope = setup.Services.CreateAsyncScope())
            {
                await scope
                    .ServiceProvider.GetRequiredService<SalesDbContext>()
                    .Database.MigrateAsync(startup.Token);
                await scope
                    .ServiceProvider.GetRequiredService<InventoryDbContext>()
                    .Database.MigrateAsync(startup.Token);
            }

            await setupBroker.SetupAsync(startup.Token);
            await WorkerLogins.CreateSalesAsync(salesSetup, sales, startup.Token);
            await WorkerLogins.CreateInventoryAsync(inventorySetup, inventory, startup.Token);
            Console.WriteLine("Workflow schemas, queues and logins ready.");
            return;
        }

        // Every other workflow role runs on the two restricted logins, verified before any
        // business work and after the operator roles have admitted their Organization without a
        // connection.
        HostCredentials.RequireOnly(
            builder.Configuration,
            "workflow",
            "Sales",
            "Inventory",
            "RabbitMq"
        );
        bool operatorRole =
            role is "seed" or "reserve-order" or "read-order" or "retry-compensation";
        TenantId? organization = operatorRole
            ? new TenantId(
                AdmittedOrganizationsConfiguration
                    .SelectOrganization(builder.Configuration, admitted)
                    .Value
            )
            : null;
        await WorkerLogins.VerifySalesAsync(sales, startup.Token);
        await WorkerLogins.VerifyInventoryAsync(inventory, startup.Token);
        if (role == "inspect-sales-outbox")
        {
            await InspectSalesOutboxAsync(sales, startup.Token);
            return;
        }

        // The cross-Organization run role sets no tenant. Operator roles serve one Organization,
        // which every Sales transaction carries, so they also pass the HTTP policies.
        if (organization is null)
            builder.Services.AddSalesDatabase(sales);
        else
            builder.Services.AddSalesOperatorDatabase(sales);

        builder.Services.AddWorkflowDemo(inventory, admitted);

        if (organization is { } selected)
        {
            using var operations = builder.Build();
            await using var scope = operations.Services.CreateAsyncScope();
            scope
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(TenantContext.ForTenant(selected));
            scope
                .ServiceProvider.GetRequiredService<IActorContextInitializer>()
                .Initialize(new ActorContext(Actor.System(new ActorId("sales.workflow-demo"))));
            if (role != "seed")
            {
                var orders = scope.ServiceProvider.GetRequiredService<IStockReservationOrders>();
                Guid id = Guid.Parse(Required("OrderId"));
                var order = role switch
                {
                    "read-order" => await orders.ReadAsync(id, startup.Token),
                    "retry-compensation" => await orders.RetryCompensationAsync(
                        id,
                        Guid.Parse(Required("OperationId")),
                        startup.Token
                    ),
                    _ => await orders.StartAsync(
                        new(
                            id,
                            new(
                                Guid.Parse(Required("FirstStockId")),
                                builder.Configuration.GetValue("FirstVersion", 2L),
                                builder.Configuration.GetValue("FirstQuantity", 1m)
                            ),
                            new(
                                Guid.Parse(Required("SecondStockId")),
                                builder.Configuration.GetValue("SecondVersion", 2L),
                                builder.Configuration.GetValue("SecondQuantity", 1m)
                            )
                        ),
                        startup.Token
                    ),
                };
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(order));
            }
            else
            {
                var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
                await using var transaction = await database.Database.BeginTransactionAsync(
                    startup.Token
                );
                var commands = scope.ServiceProvider.GetRequiredService<IStockPositionCommands>();
                Guid stock = Guid.Parse(Required("StockId"));
                var opened = await commands.OpenAsync(
                    new(stock, Guid.NewGuid(), Guid.NewGuid(), "EA"),
                    startup.Token
                );
                if (opened is not StockPositionChangeResult.Changed)
                    throw new InvalidOperationException("Seed needs a new stock identity.");

                await database.SaveChangesAsync(startup.Token);
                await transaction.CommitAsync(startup.Token);
                await using var receiptScope = operations.Services.CreateAsyncScope();
                receiptScope
                    .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                    .Initialize(TenantContext.ForTenant(selected));
                var receiptDatabase =
                    receiptScope.ServiceProvider.GetRequiredService<InventoryDbContext>();
                await using var receipt = await receiptDatabase.Database.BeginTransactionAsync(
                    startup.Token
                );
                var received = await receiptScope
                    .ServiceProvider.GetRequiredService<IStockPositionCommands>()
                    .ReceiveAsync(new(stock, 1, [new StockReceipt(5)]), startup.Token);
                if (received is not StockPositionChangeResult.Changed)
                    throw new InvalidOperationException("The seed receipt did not change stock.");

                await receiptDatabase.SaveChangesAsync(startup.Token);
                await receipt.CommitAsync(startup.Token);
                Console.WriteLine("Stock seeded at version 2 with quantity 5.");
            }

            return;
        }

        if (role != "run")
            throw new InvalidOperationException(
                "Choose --role setup, seed, reserve-order, read-order, retry-compensation, inspect-sales-outbox or run."
            );

        await using var broker = await WorkflowBroker.OpenAsync(
            Required("ConnectionStrings:RabbitMq"),
            builder.Configuration["QueuePrefix"] ?? "wf1",
            startup.Token
        );
        builder.Services.AddSingleton(broker);
        // Fail before hosting if explicit setup has not installed the queues. The login checks
        // above already refused missing tables.
        await broker.RequireQueuesAsync(startup.Token);
        builder.AddServiceDefaults();
        builder
            .Services.AddOpenTelemetry()
            .WithTracing(tracing =>
                tracing
                    .AddSource("Gloaming.Messaging")
                    .AddSource("RabbitMQ.Client.Publisher", "RabbitMQ.Client.Subscriber")
            )
            .WithMetrics(metrics => metrics.AddMeter("Gloaming.Messaging"));
        builder.Services.AddPostgresOutboxDispatcher<SalesDbContext, SalesCommandPublisher>(
            SalesDbContext.Outbox,
            SalesDispatchOptions()
        );
        builder.Services.AddPostgresOutboxDispatcher<InventoryDbContext, InventoryReplyPublisher>(
            InventoryDbContext.Outbox,
            new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1))
        );
        builder.Services.AddScoped<
            IOutboxConnectionSource<SalesDbContext>,
            EfOutboxConnectionSource<SalesDbContext>
        >();
        builder.Services.AddScoped<
            IOutboxConnectionSource<InventoryDbContext>,
            EfOutboxConnectionSource<InventoryDbContext>
        >();
        builder.Services.AddScoped<
            IInboxTransactionSource<SalesDbContext>,
            EfInboxTransactionSource<SalesDbContext>
        >();
        builder.Services.AddScoped<
            IInboxTransactionSource<InventoryDbContext>,
            EfInboxTransactionSource<InventoryDbContext>
        >();
        builder.Services.AddOutboxWorker<SalesDbContext>(
            new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
        );
        builder.Services.AddOutboxWorker<InventoryDbContext>(
            new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
        );
        builder.Services.AddInboxWorker<SalesDbContext>(
            StockReservationReplyAdmission.Subscription,
            new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
        );
        builder.Services.AddInboxWorker<InventoryDbContext>(
            StockReservationAdmission.Subscription,
            new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
        );
        builder.Services.AddHostedService<WorkflowIntakeWorker>();
        using var host = builder.Build();
        await host.RunAsync();

        string Required(string key) =>
            builder.Configuration[key]
            ?? throw new InvalidOperationException("Configure " + key + ".");
    }

    // Prints one JSON line per route the run role publishes. It reads no payload and claims nothing.
    private static async Task InspectSalesOutboxAsync(
        string sales,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(sales);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (string route in SalesRoutes)
        {
            var backlog = await PostgresOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                SalesDbContext.Outbox,
                route,
                cancellationToken
            );
            Console.WriteLine(
                System.Text.Json.JsonSerializer.Serialize(
                    new { RouteKey = route, Backlog = backlog }
                )
            );
        }
    }

    private static OutboxDispatchOptions SalesDispatchOptions() =>
        new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1)) { RouteKeys = SalesRoutes };
}
