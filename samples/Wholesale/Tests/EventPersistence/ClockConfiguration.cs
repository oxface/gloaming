using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.EventPersistence;

internal static class ClockConfiguration
{
    internal static IServiceProvider WithClock(this IServiceProvider provider, DateTimeOffset time)
    {
        provider.GetRequiredService<TestClock>().Now = time;
        return provider;
    }
}
