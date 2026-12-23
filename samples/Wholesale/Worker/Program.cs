using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Samples.Wholesale.Worker.Local;
using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Microsoft.Extensions.Configuration;

// The mode is selected here and nowhere else.
if (args.FirstOrDefault() == WorkerModes.RegenerateStock)
{
    await MaintenanceHost.RunAsync(args);
    return;
}

var configuration = new ConfigurationBuilder()
    .AddEnvironmentVariables()
    .AddCommandLine(args)
    .Build();
var options = WorkerOptions.Bind(configuration);
if (options.Role == WorkerModes.Inventory)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    Environment.ExitCode = await BusinessOperations.RunAsync(configuration, deadline.Token);
    return;
}

switch (options.Transport)
{
    case WorkerModes.Broker:
        await BrokerHost.RunAsync(args);
        break;
    case WorkerModes.Local:
        await LocalHost.RunAsync(args);
        break;
    default:
        throw new InvalidOperationException(
            $"Choose --transport {WorkerModes.Broker} or {WorkerModes.Local}."
        );
}
