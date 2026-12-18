using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.AppHost;

namespace Gloaming.Samples.Wholesale.SystemTests;

internal static class WholesaleTestHost
{
    public static async Task<IDistributedApplicationTestingBuilder> CreateAsync(
        string[] arguments,
        CancellationToken cancellation
    )
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHostMarker>(
            arguments,
            cancellation
        );
        try
        {
            builder.Configuration["DcpPublisher:RandomizePorts"] = "true";
            builder.Configuration["DcpPublisher:WaitForResourceCleanup"] = "true";
            return builder;
        }
        catch
        {
            await builder.DisposeAsync();
            throw;
        }
    }
}
