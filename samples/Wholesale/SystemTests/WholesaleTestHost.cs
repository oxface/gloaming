using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Gloaming.Samples.Wholesale.E2E.AppHost;

namespace Gloaming.Samples.Wholesale.SystemTests;

internal static class WholesaleTestHost
{
    public static async Task<IDistributedApplicationTestingBuilder> CreateAsync(
        CancellationToken cancellation
    )
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHostMarker>(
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
