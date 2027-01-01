using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Tests;

public sealed class ScopeFactoryTests
{
    private static readonly TenantContext Context = TenantContext.ForTenant(
        new TenantId("tenant-a")
    );

    [Fact]
    public async Task Scopes_OfOneFactory_EachStartWithTheContextInAHolderOfTheirOwn()
    {
        await using var provider = Build(new ServiceCollection().AddTenantContext());
        var container = provider.GetRequiredService<IServiceScopeFactory>();
        var scopes = container.ForTenantContext(Context);

        TenantContextAccessor first;
        await using (var scope = scopes.CreateAsyncScope())
        {
            first = scope.ServiceProvider.GetRequiredService<TenantContextAccessor>();
            Assert.Same(Context, first.Current);
        }

        Assert.Throws<ObjectDisposedException>(() => first.Current);
        using var second = scopes.CreateScope();
        var holder = second.ServiceProvider.GetRequiredService<TenantContextAccessor>();
        Assert.NotSame(first, holder);
        Assert.Same(Context, holder.Current);
        using var plain = container.CreateScope();
        var empty = plain.ServiceProvider.GetRequiredService<ITenantContextAccessor>();
        Assert.Throws<InvalidOperationException>(() => empty.Current);
    }

    [Fact]
    public async Task Factories_OfTwoContexts_StayApart()
    {
        await using var provider = Build(new ServiceCollection().AddTenantContext());
        var container = provider.GetRequiredService<IServiceScopeFactory>();

        using var tenant = container.ForTenantContext(Context).CreateScope();
        using var tenantless = container.ForTenantContext(TenantContext.Tenantless()).CreateScope();

        Assert.Same(Context, Current(tenant));
        Assert.Null(Current(tenantless).Tenant);

        static TenantContext Current(IServiceScope scope) =>
            scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current;
    }

    [Fact]
    public async Task Factory_WrappedForASecondContext_RefusesAndDisposesTheScope()
    {
        var created = new List<TenantContextAccessor>();
        var services = new ServiceCollection().AddTenantContext();
        services.AddScoped(_ =>
        {
            var holder = new TenantContextAccessor();
            created.Add(holder);
            return holder;
        });
        await using var provider = Build(services);
        var scopes = provider
            .GetRequiredService<IServiceScopeFactory>()
            .ForTenantContext(Context)
            .ForTenantContext(Context);

        Assert.Throws<InvalidOperationException>(() => scopes.CreateScope());

        Assert.Throws<ObjectDisposedException>(() => Assert.Single(created).Current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scope_WhoseInitializationFails_IsDisposedAndTheFailureThrown(
        bool disposalFails
    )
    {
        var created = new List<FailingInitializer>();
        var services = new ServiceCollection();
        services.AddScoped<ITenantContextInitializer>(_ =>
        {
            var initializer = new FailingInitializer(disposalFails);
            created.Add(initializer);
            return initializer;
        });
        await using var provider = Build(services);
        var scopes = provider.GetRequiredService<IServiceScopeFactory>().ForTenantContext(Context);

        var thrown = Record.Exception(() => scopes.CreateScope());

        var failed = Assert.Single(created);
        Assert.True(failed.Disposed);
        if (disposalFails)
            Assert.Equal(
                [failed.Failure, failed.Cleanup],
                Assert.IsType<AggregateException>(thrown).InnerExceptions
            );
        else
            Assert.Same(failed.Failure, thrown);
    }

    [Fact]
    public async Task Factory_WithoutARegisteredInitializer_NamesItWhenAScopeIsCreated()
    {
        await using var provider = Build(new ServiceCollection());
        var scopes = provider.GetRequiredService<IServiceScopeFactory>().ForTenantContext(Context);

        var refusal = Assert.Throws<InvalidOperationException>(() => scopes.CreateScope());

        Assert.Contains(nameof(ITenantContextInitializer), refusal.Message);
    }

    [Fact]
    public async Task NullArguments_OnWrapping_AreRejected()
    {
        await using var provider = Build(new ServiceCollection());
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        Assert.Throws<ArgumentNullException>("context", () => scopes.ForTenantContext(null!));
        Assert.Throws<ArgumentNullException>("scopes", () =>
            ((IServiceScopeFactory)null!).ForTenantContext(Context)
        );
    }

    private static ServiceProvider Build(IServiceCollection services) =>
        services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

    private sealed class FailingInitializer(bool disposalFails)
        : ITenantContextInitializer,
            IDisposable
    {
        public TimeoutException Failure { get; } = new();

        public IOException Cleanup { get; } = new();

        public bool Disposed { get; private set; }

        public void Initialize(TenantContext context) => throw Failure;

        public void Dispose()
        {
            Disposed = true;
            if (disposalFails)
                throw Cleanup;
        }
    }
}
