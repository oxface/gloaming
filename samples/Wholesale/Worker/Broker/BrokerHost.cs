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
    internal static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        string role = builder.Configuration["role"] ?? "run";
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        if (role == "setup-sales-replies")
        {
            await SalesReplyDatabase.ProvisionAsync(
                Required("ConnectionStrings:SalesRepliesSetup"),
                Required("ConnectionStrings:SalesReplies"),
                startup.Token
            );
            Console.WriteLine("Sales reply role, policies and grants ready.");
            return;
        }

        if (role == "process-sales-replies")
        {
            HostCredentials.RequireOnly(builder.Configuration, "Sales reply", "SalesReplies");
            string runtime = Required("ConnectionStrings:SalesReplies");
            builder.Services.AddSalesReservationReplyProcessing(
                runtime,
                AdmittedOrganizationsConfiguration.Read(builder.Configuration),
                Required(AdmittedOrganizationsConfiguration.OrganizationSetting)
            );
            await SalesReplyDatabase.VerifyAsync(runtime, startup.Token);
            builder.Services.AddScoped<
                IInboxTransactionSource<SalesDbContext>,
                EfInboxTransactionSource<SalesDbContext>
            >();
            builder.Services.AddInboxWorker<SalesDbContext>(
                StockReservationReplyAdmission.Subscription,
                new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
            );
            builder.AddServiceDefaults();
            builder
                .Services.AddOpenTelemetry()
                .WithTracing(tracing => tracing.AddSource("Gloaming.Messaging"))
                .WithMetrics(metrics => metrics.AddMeter("Gloaming.Messaging"));
            using var replyHost = builder.Build();
            await replyHost.RunAsync();
            return;
        }

        if (role == "setup-sales-dispatch")
        {
            await SalesDispatchDatabase.ProvisionAsync(
                Required("ConnectionStrings:SalesDispatchSetup"),
                Required("ConnectionStrings:SalesDispatch"),
                startup.Token
            );
            Console.WriteLine("Sales dispatch role and grants ready.");
            return;
        }

        if (role is "dispatch-sales" or "inspect-sales-outbox")
        {
            HostCredentials.RequireOnly(
                builder.Configuration,
                "Sales dispatch",
                "SalesDispatch",
                "RabbitMq"
            );
            string runtime = Required("ConnectionStrings:SalesDispatch");
            await SalesDispatchDatabase.VerifyAsync(runtime, startup.Token);
            if (role == "inspect-sales-outbox")
            {
                await using var connection = new NpgsqlConnection(runtime);
                await connection.OpenAsync(startup.Token);
                await using var transaction = await connection.BeginTransactionAsync(startup.Token);
                foreach (
                    string route in new[]
                    {
                        "inventory.issue-stock",
                        "inventory.reserve-stock",
                        "inventory.release-reservation",
                    }
                )
                {
                    var backlog = await PostgresOutboxDiagnostics.ReadBacklogAsync(
                        transaction,
                        SalesDbContext.Outbox,
                        route,
                        startup.Token
                    );
                    Console.WriteLine(
                        System.Text.Json.JsonSerializer.Serialize(
                            new { RouteKey = route, Backlog = backlog }
                        )
                    );
                }

                return;
            }

            await using var dispatchBroker = await WorkflowBroker.OpenAsync(
                Required("ConnectionStrings:RabbitMq"),
                builder.Configuration["QueuePrefix"] ?? "wf1",
                startup.Token
            );
            await dispatchBroker.RequireQueuesAsync(startup.Token);
            builder.Services.AddSingleton(dispatchBroker);
            builder.Services.AddDbContext<SalesOutboxDbContext>(options =>
                options.UseNpgsql(runtime)
            );
            builder.Services.AddPostgresOutboxDispatcher<
                SalesOutboxDbContext,
                SalesCommandPublisher
            >(SalesDbContext.Outbox, SalesDispatchOptions());
            builder.Services.AddScoped<
                IOutboxConnectionSource<SalesOutboxDbContext>,
                EfOutboxConnectionSource<SalesOutboxDbContext>
            >();
            builder.Services.AddOutboxWorker<SalesOutboxDbContext>(
                new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
            );
            builder.AddServiceDefaults();
            builder
                .Services.AddOpenTelemetry()
                .WithTracing(tracing =>
                    tracing.AddSource("Gloaming.Messaging").AddSource("RabbitMQ.Client.Publisher")
                )
                .WithMetrics(metrics => metrics.AddMeter("Gloaming.Messaging"));
            using var dispatchHost = builder.Build();
            await dispatchHost.RunAsync();
            return;
        }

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
            role
            is "start"
                or "read"
                or "seed"
                or "reserve-order"
                or "read-order"
                or "retry-compensation";
        TenantId? organization = operatorRole
            ? new TenantId(
                AdmittedOrganizationsConfiguration
                    .SelectOrganization(builder.Configuration, admitted)
                    .Value
            )
            : null;
        await WorkerLogins.VerifySalesAsync(sales, startup.Token);
        await WorkerLogins.VerifyInventoryAsync(inventory, startup.Token);
        // The cross-Organization run role sets no tenant. Operator roles serve one Organization,
        // which every Sales transaction carries, so they also pass the HTTP and reply policies.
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
            var requests = scope.ServiceProvider.GetRequiredService<IStockIssueRequests>();
            if (role is "reserve-order" or "read-order" or "retry-compensation")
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
            else if (role == "seed")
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
            else
            {
                Guid request = Guid.Parse(Required("RequestId"));
                var progress =
                    role == "read"
                        ? await requests.ReadAsync(request, startup.Token)
                        : await requests.StartAsync(
                            new(
                                request,
                                Guid.Parse(Required("StockId")),
                                builder.Configuration.GetValue("ExpectedVersion", 2L),
                                builder.Configuration.GetValue("Quantity", 1m),
                                DateTimeOffset.Parse(
                                    Required("ReplyDeadline"),
                                    System.Globalization.CultureInfo.InvariantCulture
                                )
                            ),
                            startup.Token
                        );
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(progress));
            }

            return;
        }

        if (role != "run")
            throw new InvalidOperationException(
                "Choose --role setup, seed, start, read, reserve-order, read-order, retry-compensation or run."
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
            StockIssueReplyAdmission.Subscription,
            new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
        );
        builder.Services.AddInboxWorker<InventoryDbContext>(
            StockIssueMessageAdmission.Subscription,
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
        builder.Services.AddHostedService<StockIssueDeadlineWorker>();
        using var host = builder.Build();
        await host.RunAsync();

        string Required(string key) =>
            builder.Configuration[key]
            ?? throw new InvalidOperationException("Configure " + key + ".");
    }

    private static OutboxDispatchOptions SalesDispatchOptions() =>
        new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1))
        {
            RouteKeys =
            [
                "inventory.issue-stock",
                "inventory.reserve-stock",
                "inventory.release-reservation",
            ],
        };
}
