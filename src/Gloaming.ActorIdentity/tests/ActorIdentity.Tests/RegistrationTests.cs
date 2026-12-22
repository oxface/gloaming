using Gloaming.ActorIdentity;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ActorIdentity.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public async Task ReaderAndInitializer_InEachScope_ResolveThatScopesOwnHolder()
    {
        var services = new ServiceCollection();
        Assert.Same(services, services.AddActorContext());
        services.AddActorContext();
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

        ActorContextAccessor first;
        await using (var operation = provider.CreateAsyncScope())
        {
            var scope = operation.ServiceProvider;
            first = scope.GetRequiredService<ActorContextAccessor>();
            Assert.Same(first, scope.GetRequiredService<IActorContextAccessor>());
            Assert.Same(first, scope.GetRequiredService<IActorContextInitializer>());

            var context = new ActorContext(Actor.System(new ActorId("invoice-worker")));
            scope.GetRequiredService<IActorContextInitializer>().Initialize(context);
            Assert.Same(context, scope.GetRequiredService<IActorContextAccessor>().Current);
        }

        // The scope disposed its holder; the next scope starts with its own, uninitialized.
        Assert.Throws<ObjectDisposedException>(() => first.Current);
        await using var next = provider.CreateAsyncScope();
        var reader = next.ServiceProvider.GetRequiredService<IActorContextAccessor>();
        Assert.NotSame(first, reader);
        Assert.Throws<InvalidOperationException>(() => reader.Current);
    }

    [Fact]
    public void Registration_WithNullServices_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddActorContext());
}
