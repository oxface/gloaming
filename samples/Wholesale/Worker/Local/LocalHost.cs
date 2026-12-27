using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.ServiceDefaults;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Samples.Wholesale.Worker.Local;

internal static class LocalHost
{
    private const string OperatorActor = "sales.local-workflow-demo";
    private const decimal DefaultQuantity = 2m;

    internal static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        var options = WorkerOptions.Bind(builder.Configuration);
        var admitted = options.AdmitOrganizations();
        string sales = options.ConnectionStrings.RequireSales();
        string inventory = options.ConnectionStrings.RequireInventory();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        if (options.Role == WorkerModes.Setup)
        {
            await SetUpAsync(builder, options, admitted, startup.Token);
            return;
        }

        // Every other local role runs on the two restricted logins, verified before any
        // business work. A missing login or missing tables fail here, after the operator roles
        // have admitted their Organization without a connection.
        HostCredentials.RequireOnly(builder.Configuration, "local workflow", "Sales", "Inventory");
        var work = ComposeRole(builder, options, admitted);
        await WorkerLogins.VerifySalesAsync(sales, startup.Token);
        await WorkerLogins.VerifyInventoryAsync(inventory, startup.Token);
        if (work is null)
            throw new InvalidOperationException(
                $"Choose --role {WorkerModes.Setup}, {WorkerModes.Seed}, {WorkerModes.Start}, "
                    + $"{WorkerModes.Read}, {WorkerModes.RetryCompensation} or {WorkerModes.Run}."
            );

        using var host = builder.Build();
        await work(host, startup.Token);
    }

    // Only finite setup holds the table owners' connections. It migrates with them and creates
    // the restricted logins that every other local role runs on.
    private static async Task SetUpAsync(
        HostApplicationBuilder builder,
        WorkerOptions options,
        AdmittedOrganizations admitted,
        CancellationToken cancellationToken
    )
    {
        var lease = Lease(options);
        string sales = options.ConnectionStrings.RequireSales();
        string inventory = options.ConnectionStrings.RequireInventory();
        string salesSetup = options.ConnectionStrings.RequireSalesSetup();
        string inventorySetup = options.ConnectionStrings.RequireInventorySetup();
        builder.Services.AddSalesDatabase(salesSetup);
        builder.Services.AddLocalReservationDemo(inventorySetup, admitted, lease);
        using var setup = builder.Build();
        await LocalWorkflowSetup.MigrateAsync(setup.Services, cancellationToken);
        await WorkerLogins.CreateSalesAsync(salesSetup, sales, cancellationToken);
        await WorkerLogins.CreateInventoryAsync(inventorySetup, inventory, cancellationToken);
        Console.WriteLine("Local workflow schemas and logins ready.");
    }

    // Reads the selected role's values and registers its services, without a connection. A role
    // this transport does not have gives no work and is refused after the login check.
    private static Func<IHost, CancellationToken, Task>? ComposeRole(
        HostApplicationBuilder builder,
        WorkerOptions options,
        AdmittedOrganizations admitted
    )
    {
        var lease = Lease(options);
        string sales = options.ConnectionStrings.RequireSales();
        string inventory = options.ConnectionStrings.RequireInventory();
        // The cross-Organization run role sets no tenant.
        if (options.Role == WorkerModes.Run)
        {
            builder.Services.AddSalesDatabase(sales);
            builder.Services.AddLocalReservationDemo(inventory, admitted, lease);
            builder.Services.AddLocalReservationWorkers();
            return async (host, startup) =>
            {
                await WorkerStorage.VerifyAsync(host.Services, sales, inventory, startup);
                // The startup deadline bounds setup only, not the running host.
                await host.RunAsync(CancellationToken.None);
            };
        }

        // Operator roles serve one Organization, which every Sales transaction carries, so they
        // also pass the HTTP policies.
        string organization = options.SelectOrganization(admitted).Value;
        builder.Services.AddSalesOperatorDatabase(sales);
        builder.Services.AddLocalReservationDemo(inventory, admitted, lease);
        if (options.Role == WorkerModes.Seed)
        {
            Guid stock = WorkerOptions.Require<Guid>(options.StockId, nameof(options.StockId));
            return (host, token) =>
                ReservationStockSeed.SeedAsync(host.Services, stock, organization, token);
        }

        var command = options.Role switch
        {
            WorkerModes.Start => ReservationOrderCommands.Start(options, DefaultQuantity),
            WorkerModes.Read => ReservationOrderCommands.Read(options),
            WorkerModes.RetryCompensation => ReservationOrderCommands.RetryCompensation(options),
            _ => null,
        };
        if (command is null)
            return null;

        return (host, token) =>
            ReservationOrderCommands.RunAsync(
                host.Services,
                new TenantId(organization),
                OperatorActor,
                command,
                token
            );
    }

    private static TimeSpan Lease(WorkerOptions options) =>
        TimeSpan.FromSeconds(
            WorkerOptions.Require<int>(options.LeaseSeconds, nameof(options.LeaseSeconds))
        );
}
