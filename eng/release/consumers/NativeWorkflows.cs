using Gloaming.Agents.Workflows;
using ReviewedAgentConsumer;

if (
    typeof(NativeWorkflowExecution)
        .Assembly.GetReferencedAssemblies()
        .Any(x => x.Name!.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
)
    throw new InvalidOperationException("Native lifecycle helpers must remain EF-free.");

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
await ReviewedAgentJourney.ReviewAsync(timeout.Token);
await ReviewedAgentJourney.FailureAsync(timeout.Token);
await ReviewedAgentJourney.CancellationAsync(timeout.Token);
Console.WriteLine("PASS independently packaged native workflow reconstruction and execution");
