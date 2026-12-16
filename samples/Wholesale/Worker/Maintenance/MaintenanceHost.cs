using Gloaming.Samples.Wholesale.ServiceDefaults;
using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Maintenance;

internal static class MaintenanceHost
{
    internal static async Task RunAsync(string[] args)
    {
        if (args.FirstOrDefault() == "--regenerate-stock")
        {
            if (
                args.Length != 3
                || string.IsNullOrWhiteSpace(args[1])
                || !Guid.TryParse(args[2], out var id)
                || id == Guid.Empty
            )
            {
                Console.Error.WriteLine(
                    "Usage: --regenerate-stock <organization-key> <stock-position-id>"
                );
                Environment.ExitCode = 64;
                return;
            }

            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            string? maintenanceConnection = configuration["ConnectionStrings:Inventory"];
            if (string.IsNullOrWhiteSpace(maintenanceConnection))
            {
                Console.Error.WriteLine(
                    "Set ConnectionStrings__Inventory to the worker's Inventory login."
                );
                Environment.ExitCode = 64;
                return;
            }

            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, signal) =>
            {
                signal.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += cancel;
            try
            {
                // Runs on the worker's restricted Inventory login, verified before any history
                // is read.
                try
                {
                    HostCredentials.RequireOnly(configuration, "stock regeneration", "Inventory");
                    // Npgsql does not observe cancellation while a connection is authenticating,
                    // so the host stops waiting itself. This ends the wait, not the provider's
                    // open; process exit closes the abandoned connection.
                    await WorkerLogins
                        .VerifyInventoryAsync(maintenanceConnection, cancellation.Token)
                        .WaitAsync(cancellation.Token);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    // Ctrl+C before any history is read keeps the pre-commit cancellation status.
                    Console.Error.WriteLine(
                        "Stock regeneration was cancelled during its login check; nothing was read."
                    );
                    Environment.ExitCode = 130;
                    return;
                }
                catch (InvalidOperationException refused)
                {
                    Console.Error.WriteLine(refused.Message);
                    Environment.ExitCode = 64;
                    return;
                }

                await using var maintenance = StockRegeneration
                    .CreateServices(maintenanceConnection)
                    .BuildServiceProvider(
                        new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
                    );
                Environment.ExitCode = await StockRegeneration.RunAsync(
                    maintenance.GetRequiredService<IServiceScopeFactory>(),
                    args[1],
                    id,
                    Console.Out,
                    cancellation.Token
                );
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
            }

            return;
        }
    }
}
