using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// A registration keeps the route selection it was given. The dispatcher admits its options when it
// is resolved, so a key the rule refuses shows whether a later change to the caller's list reached it.
public static class RouteSelection
{
    public static async Task IsFixedAtRegistrationAsync<TStore>(
        Action<IServiceCollection, OutboxDispatchOptions> register
    )
    {
        List<string> routes = ["billing.invoiced"];
        var services = new ServiceCollection();
        register(
            services,
            new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                RouteKeys = routes,
            }
        );
        routes.Add("refused ");

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IOutboxDispatcher<TStore>>());
    }
}
