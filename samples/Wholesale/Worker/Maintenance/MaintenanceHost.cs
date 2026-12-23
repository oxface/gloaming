using Gloaming.Samples.Wholesale.ServiceDefaults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Worker.Maintenance;

internal static class MaintenanceHost
{
    internal static async Task RunAsync(string[] args)
    {
        if (
            args.Length != 3
            || string.IsNullOrWhiteSpace(args[1])
            || !Guid.TryParse(args[2], out var id)
            || id == Guid.Empty
        )
        {
            Console.Error.WriteLine(
                $"Usage: {WorkerModes.RegenerateStock} <organization-key> <stock-position-id>"
            );
            Environment.ExitCode = 64;
            return;
        }

        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        string? connection = WorkerOptions.Bind(configuration).ConnectionStrings.Inventory;
        if (string.IsNullOrWhiteSpace(connection))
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
            Environment.ExitCode = await RegenerateAsync(
                configuration,
                connection,
                args[1],
                id,
                cancellation.Token
            );
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    // Runs on the worker's restricted Inventory login, verified before any history is read.
    private static async Task<int> RegenerateAsync(
        IConfiguration configuration,
        string connection,
        string organizationKey,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        try
        {
            HostCredentials.RequireOnly(configuration, "stock regeneration", "Inventory");
            await WorkerLogins.VerifyInventoryAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ctrl+C before any history is read keeps the pre-commit cancellation status.
            Console.Error.WriteLine(
                "Stock regeneration was cancelled during its login check; nothing was read."
            );
            return 130;
        }
        catch (InvalidOperationException refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 64;
        }

        await using var maintenance = StockRegeneration
            .CreateServices(connection)
            .BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
        return await StockRegeneration.RunAsync(
            maintenance.GetRequiredService<IServiceScopeFactory>(),
            organizationKey,
            id,
            Console.Out,
            cancellationToken
        );
    }
}
