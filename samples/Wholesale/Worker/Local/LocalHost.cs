using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.ServiceDefaults;
using Gloaming.Samples.Wholesale.Worker.Local;
using Gloaming.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Samples.Wholesale.Worker.Local;

internal static class LocalHost
{
    internal static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        string role = builder.Configuration["role"] ?? "run";
        var admitted = AdmittedOrganizationsConfiguration.Read(builder.Configuration);
        var lease = TimeSpan.FromSeconds(builder.Configuration.GetValue("LeaseSeconds", 10));
        string sales = Required("ConnectionStrings:Sales");
        string inventory = Required("ConnectionStrings:Inventory");
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        if (role == "setup")
        {
            // Only finite setup holds the table owners' connections. It migrates with them and
            // creates the restricted logins that every other local role runs on.
            string salesSetup = Required("ConnectionStrings:SalesSetup");
            string inventorySetup = Required("ConnectionStrings:InventorySetup");
            builder.Services.AddSalesDatabase(salesSetup);
            builder.Services.AddLocalReservationDemo(inventorySetup, admitted, lease);
            using var setup = builder.Build();
            await LocalWorkflowSetup.MigrateAsync(setup.Services, startup.Token);
            await WorkerLogins.CreateSalesAsync(salesSetup, sales, startup.Token);
            await WorkerLogins.CreateInventoryAsync(inventorySetup, inventory, startup.Token);
            Console.WriteLine("Local workflow schemas and logins ready.");
            return;
        }

        // Every other local role runs on the two restricted logins, verified before any
        // business work. A missing login or missing tables fail here, after the operator roles
        // have admitted their Organization without a connection.
        HostCredentials.RequireOnly(builder.Configuration, "local workflow", "Sales", "Inventory");
        string? organization =
            role == "run"
                ? null
                : AdmittedOrganizationsConfiguration
                    .SelectOrganization(builder.Configuration, admitted)
                    .Value;
        await WorkerLogins.VerifySalesAsync(sales, startup.Token);
        await WorkerLogins.VerifyInventoryAsync(inventory, startup.Token);
        // The cross-Organization run role sets no tenant. Operator roles serve one Organization,
        // which every Sales transaction carries, so they also pass the HTTP and reply policies.
        if (role == "run")
            builder.Services.AddSalesDatabase(sales);
        else
            builder.Services.AddSalesOperatorDatabase(sales);

        builder.Services.AddLocalReservationDemo(inventory, admitted, lease);
        if (role == "run")
            builder.Services.AddLocalReservationWorkers();

        using var host = builder.Build();
        if (role == "run")
        {
            await host.RunAsync();
            return;
        }

        if (role == "seed")
        {
            await LocalWorkflowSetup.SeedAsync(
                host.Services,
                Guid.Parse(Required("StockId")),
                organization!,
                startup.Token
            );
            return;
        }

        if (role is not ("start" or "read" or "retry-compensation"))
            throw new InvalidOperationException(
                "Choose --role setup, seed, start, read, retry-compensation or run."
            );

        await using var operation = host.Services.CreateAsyncScope();
        operation
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(organization!)));
        operation
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.System(new ActorId("sales.local-workflow-demo"))));
        var orders = operation.ServiceProvider.GetRequiredService<IStockReservationOrders>();
        Guid orderId = Guid.Parse(Required("OrderId"));
        var result = role switch
        {
            "read" => await orders.ReadAsync(orderId, startup.Token),
            "retry-compensation" => await orders.RetryCompensationAsync(
                orderId,
                Guid.Parse(Required("OperationId")),
                startup.Token
            ),
            _ => await orders.StartAsync(
                new(
                    orderId,
                    new(
                        Guid.Parse(Required("FirstStockId")),
                        builder.Configuration.GetValue("FirstVersion", 2L),
                        builder.Configuration.GetValue("FirstQuantity", 2m)
                    ),
                    new(
                        Guid.Parse(Required("SecondStockId")),
                        builder.Configuration.GetValue("SecondVersion", 2L),
                        builder.Configuration.GetValue("SecondQuantity", 2m)
                    )
                ),
                startup.Token
            ),
        };
        Console.WriteLine(JsonSerializer.Serialize(result));

        string Required(string key) =>
            builder.Configuration[key]
            ?? throw new InvalidOperationException("Configure " + key + ".");
    }
}
