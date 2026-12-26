using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;

internal static class ClockConfiguration
{
    internal static IServiceProvider WithClock(this IServiceProvider provider, DateTimeOffset time)
    {
        provider.GetRequiredService<DemoClock>().Now = time;
        return provider;
    }
}
