using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public async Task ReaderAndInitializer_InEachScope_ResolveThatScopesOwnHolder()
    {
        var services = new ServiceCollection();
        Assert.Same(services, services.AddTenantContext());
        services.AddTenantContext();
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

        TenantContextAccessor first;
        await using (var operation = provider.CreateAsyncScope())
        {
            var scope = operation.ServiceProvider;
            first = scope.GetRequiredService<TenantContextAccessor>();
            Assert.Same(first, scope.GetRequiredService<ITenantContextAccessor>());
            Assert.Same(first, scope.GetRequiredService<ITenantContextInitializer>());

            var context = TenantContext.ForTenant(new TenantId("tenant-a"));
            scope.GetRequiredService<ITenantContextInitializer>().Initialize(context);
            Assert.Same(context, scope.GetRequiredService<ITenantContextAccessor>().Current);
        }

        // The scope disposed its holder; the next scope starts with its own, uninitialized.
        Assert.Throws<ObjectDisposedException>(() => first.Current);
        await using var next = provider.CreateAsyncScope();
        var reader = next.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
        Assert.NotSame(first, reader);
        Assert.Throws<InvalidOperationException>(() => reader.Current);
    }

    [Fact]
    public void Registration_WithNullServices_IsRejected() =>
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddTenantContext());
}
