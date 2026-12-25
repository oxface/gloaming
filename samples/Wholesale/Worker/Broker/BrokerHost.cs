using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.ServiceDefaults;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

internal static class BrokerHost
{
    private const string OperatorActor = "sales.workflow-demo";
    private const decimal DefaultQuantity = 1m;

    internal static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        var options = WorkerOptions.Bind(builder.Configuration);
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var admitted = options.AdmitOrganizations();
        string sales = options.ConnectionStrings.RequireSales();
        string inventory = options.ConnectionStrings.RequireInventory();
        if (options.Role == WorkerModes.Setup)
        {
            await SetUpAsync(builder, options, admitted, startup.Token);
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
        var work = ComposeRole(builder, options, admitted);
        await WorkerLogins.VerifySalesAsync(sales, startup.Token);
        await WorkerLogins.VerifyInventoryAsync(inventory, startup.Token);
        if (work is null)
            throw new InvalidOperationException(
                $"Choose --role {WorkerModes.Setup}, {WorkerModes.Seed}, {WorkerModes.ReserveOrder}, "
                    + $"{WorkerModes.ReadOrder}, {WorkerModes.RetryCompensation}, "
                    + $"{WorkerModes.InspectSalesOutbox} or {WorkerModes.Run}."
            );

        await work(startup.Token);
    }

    // Of the workflow roles, only finite setup holds the table owners' connections. It migrates
    // with them and creates the restricted logins the other workflow roles run on.
    private static async Task SetUpAsync(
        HostApplicationBuilder builder,
        WorkerOptions options,
        AdmittedOrganizations admitted,
        CancellationToken cancellationToken
    )
    {
        string sales = options.ConnectionStrings.RequireSales();
        string inventory = options.ConnectionStrings.RequireInventory();
        string salesSetup = options.ConnectionStrings.RequireSalesSetup();
        string inventorySetup = options.ConnectionStrings.RequireInventorySetup();
        string rabbitMq = options.ConnectionStrings.RequireRabbitMq();
        string queuePrefix = options.RequireQueuePrefix();
        builder.Services.AddSalesDatabase(salesSetup);
        builder.Services.AddWorkflowDemo(inventorySetup, admitted);
        await using var broker = await WorkflowBroker.OpenAsync(
            rabbitMq,
            queuePrefix,
            cancellationToken
        );
        builder.Services.AddSingleton(broker);
        using var setup = builder.Build();
        await using (var scope = setup.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<SalesDbContext>()
                .Database.MigrateAsync(cancellationToken);
            await scope
                .ServiceProvider.GetRequiredService<InventoryDbContext>()
                .Database.MigrateAsync(cancellationToken);
        }

        await broker.SetupAsync(cancellationToken);
        await WorkerLogins.CreateSalesAsync(salesSetup, sales, cancellationToken);
        await WorkerLogins.CreateInventoryAsync(inventorySetup, inventory, cancellationToken);
        Console.WriteLine("Workflow schemas, queues and logins ready.");
    }

    // Reads the selected role's values and registers its services, without a connection. A role
    // this transport does not have gives no work and is refused after the login check.
    private static Func<CancellationToken, Task>? ComposeRole(
        HostApplicationBuilder builder,
        WorkerOptions options,
        AdmittedOrganizations admitted
    )
    {
        TenantId organization;
        switch (options.Role)
        {
            case WorkerModes.InspectSalesOutbox:
                string sales = options.ConnectionStrings.RequireSales();
                return token => InspectSalesOutboxAsync(sales, token);
            case WorkerModes.Run:
                string rabbitMq = options.ConnectionStrings.RequireRabbitMq();
                string queuePrefix = options.RequireQueuePrefix();
                string salesLogin = options.ConnectionStrings.RequireSales();
                string inventoryLogin = options.ConnectionStrings.RequireInventory();
                // The cross-Organization run role sets no tenant.
                builder.Services.AddSalesDatabase(salesLogin);
                builder.Services.AddWorkflowDemo(inventoryLogin, admitted);
                return token =>
                    RunWorkersAsync(
                        builder,
                        salesLogin,
                        inventoryLogin,
                        rabbitMq,
                        queuePrefix,
                        token
                    );
            case WorkerModes.Seed:
                organization = ComposeOperator(builder, options, admitted);
                Guid stock = WorkerOptions.Require<Guid>(options.StockId, nameof(options.StockId));
                return token => SeedAsync(builder, organization, stock, token);
            case WorkerModes.ReserveOrder:
                organization = ComposeOperator(builder, options, admitted);
                return Operate(
                    builder,
                    organization,
                    ReservationOrderCommands.Start(options, DefaultQuantity)
                );
            case WorkerModes.ReadOrder:
                organization = ComposeOperator(builder, options, admitted);
                return Operate(builder, organization, ReservationOrderCommands.Read(options));
            case WorkerModes.RetryCompensation:
                organization = ComposeOperator(builder, options, admitted);
                return Operate(
                    builder,
                    organization,
                    ReservationOrderCommands.RetryCompensation(options)
                );
            default:
                return null;
        }
    }

    // Operator roles serve one Organization, which every Sales transaction carries, so they also
    // pass the HTTP policies.
    private static TenantId ComposeOperator(
        HostApplicationBuilder builder,
        WorkerOptions options,
        AdmittedOrganizations admitted
    )
    {
        var organization = new TenantId(options.SelectOrganization(admitted).Value);
        builder.Services.AddSalesOperatorDatabase(options.ConnectionStrings.RequireSales());
        builder.Services.AddWorkflowDemo(options.ConnectionStrings.RequireInventory(), admitted);
        return organization;
    }

    private static Func<CancellationToken, Task> Operate(
        HostApplicationBuilder builder,
        TenantId organization,
        Func<IStockReservationOrders, CancellationToken, Task<StockReservationOrder?>> command
    ) =>
        async token =>
        {
            using var operations = builder.Build();
            await ReservationOrderCommands.RunAsync(
                operations.Services,
                organization,
                OperatorActor,
                command,
                token
            );
        };

    private static async Task SeedAsync(
        HostApplicationBuilder builder,
        TenantId organization,
        Guid stock,
        CancellationToken cancellationToken
    )
    {
        using var operations = builder.Build();
        await using var scope = operations.Services.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(organization));
        scope
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.System(new ActorId(OperatorActor))));
        var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var commands = scope.ServiceProvider.GetRequiredService<IStockPositionCommands>();
        var opened = await commands.OpenAsync(
            new(stock, Guid.NewGuid(), Guid.NewGuid(), "EA"),
            cancellationToken
        );
        if (opened is not StockPositionChangeResult.Changed)
            throw new InvalidOperationException("Seed needs a new stock identity.");

        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await using var receiptScope = operations.Services.CreateAsyncScope();
        receiptScope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(organization));
        var receiptDatabase = receiptScope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await using var receipt = await receiptDatabase.Database.BeginTransactionAsync(
            cancellationToken
        );
        var received = await receiptScope
            .ServiceProvider.GetRequiredService<IStockPositionCommands>()
            .ReceiveAsync(new(stock, 1, [new StockReceipt(5)]), cancellationToken);
        if (received is not StockPositionChangeResult.Changed)
            throw new InvalidOperationException("The seed receipt did not change stock.");

        await receiptDatabase.SaveChangesAsync(cancellationToken);
        await receipt.CommitAsync(cancellationToken);
        Console.WriteLine("Stock seeded at version 2 with quantity 5.");
    }

    private static async Task RunWorkersAsync(
        HostApplicationBuilder builder,
        string sales,
        string inventory,
        string rabbitMq,
        string queuePrefix,
        CancellationToken startup
    )
    {
        await using var broker = await WorkflowBroker.OpenAsync(rabbitMq, queuePrefix, startup);
        builder.Services.AddSingleton(broker);
        // Fail before hosting if explicit setup has not installed the queues. The login checks
        // already refused missing tables.
        await broker.RequireQueuesAsync(startup);
        builder.AddServiceDefaults();
        builder
            .Services.AddOpenTelemetry()
            .WithTracing(tracing =>
                tracing
                    .AddSource("Gloaming.Messaging")
                    .AddSource("RabbitMQ.Client.Publisher", "RabbitMQ.Client.Subscriber")
            )
            .WithMetrics(metrics => metrics.AddMeter("Gloaming.Messaging"));
        AddMessagingWorkers(builder.Services);
        using var host = builder.Build();
        await WorkerStorage.VerifyAsync(host.Services, sales, inventory, startup);
        // The startup deadline bounds setup only, not the running host.
        await host.RunAsync(CancellationToken.None);
    }

    private static void AddMessagingWorkers(IServiceCollection services)
    {
        var dispatch = new OutboxDispatchOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(10),
            RetryDelay = TimeSpan.FromSeconds(1),
        };
        services.AddPostgresOutboxDispatcher<SalesDbContext, SalesCommandPublisher>(
            SalesDbContext.Outbox,
            dispatch with
            {
                RouteKeys = ReservationRoutes.SalesCommands,
            }
        );
        services.AddPostgresOutboxDispatcher<InventoryDbContext, InventoryReplyPublisher>(
            InventoryDbContext.Outbox,
            dispatch
        );
        services.AddEfOutboxConnectionSource<SalesDbContext>();
        services.AddEfOutboxConnectionSource<InventoryDbContext>();
        services.AddEfInboxTransactionSource<SalesDbContext>();
        services.AddEfInboxTransactionSource<InventoryDbContext>();
        var polling = new WorkerPollingOptions();
        services.AddOutboxWorker<SalesDbContext>(polling);
        services.AddOutboxWorker<InventoryDbContext>(polling);
        services.AddInboxWorker<SalesDbContext>(
            StockReservationReplyAdmission.Subscription,
            polling
        );
        services.AddInboxWorker<InventoryDbContext>(
            StockReservationAdmission.Subscription,
            polling
        );
        services.AddHostedService<WorkflowIntakeWorker>();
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
        foreach (string route in ReservationRoutes.SalesCommands)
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
}
