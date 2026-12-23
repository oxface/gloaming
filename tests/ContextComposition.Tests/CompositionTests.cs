using Gloaming.ActorIdentity;
using Gloaming.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ContextCompositionTests;

// The composition recipe in src/Gloaming.Tenancy/docs/composition.md, run as written: one holder
// per family and native DI scope, registered by AddActorContext and AddTenantContext. Scope
// lifetimes are Microsoft DI's; single assignment and disposal are proven in each family suite.
public sealed class CompositionTests
{
    [Fact]
    public async Task ActorAndTenant_ThroughTheDocumentedRecipe_AreReadBackInOneOperationScope()
    {
        using var provider = Build();
        await using var operation = provider.CreateAsyncScope();
        var scope = operation.ServiceProvider;
        var executor = Actor.System(new ActorId("invoice-worker"));
        var initiator = Actor.Human(new ActorId("user-7"));
        scope
            .GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(executor, initiator));
        scope
            .GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId("tenant-a")));

        Assert.Equal(
            new Snapshot(
                ActorKind.System,
                new ActorId("invoice-worker"),
                initiator,
                new TenantId("tenant-a")
            ),
            RequiredOperation(scope).Read()
        );
    }

    [Theory]
    [InlineData("missing-actor")]
    [InlineData("missing-tenant")]
    [InlineData("anonymous")]
    [InlineData("tenantless")]
    public void ConsumerRead_WithoutAnIdentifiedActorOrASelectedTenant_IsRejected(string mode)
    {
        using var provider = Build();
        using var scope = provider.CreateScope();
        var human = Actor.Human(new ActorId("user-7"));
        if (mode != "missing-actor")
            scope
                .ServiceProvider.GetRequiredService<IActorContextInitializer>()
                .Initialize(new ActorContext(mode == "anonymous" ? Actor.Anonymous : human, human));

        if (mode != "missing-tenant")
            scope
                .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                .Initialize(
                    mode == "tenantless"
                        ? TenantContext.Tenantless()
                        : TenantContext.ForTenant(new TenantId("tenant-a"))
                );

        // An initiator cannot satisfy the executing-actor requirement; an identified
        // actor cannot satisfy the selected-tenant requirement.
        var consumer = RequiredOperation(scope.ServiceProvider);
        if (mode == "anonymous")
            Assert.Throws<IdentifiedActorRequiredException>(consumer.Read);
        else if (mode == "tenantless")
            Assert.Throws<TenantRequiredException>(consumer.Read);
        else
            Assert.Throws<InvalidOperationException>(consumer.Read);
    }

    private static ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddActorContext();
        services.AddTenantContext();
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static Operation RequiredOperation(IServiceProvider services) =>
        new(
            services.GetRequiredService<IActorContextAccessor>(),
            services.GetRequiredService<ITenantContextAccessor>()
        );

    // Consumer-owned requirements, without an invented business module or a new runtime.
    private sealed class Operation(IActorContextAccessor actors, ITenantContextAccessor tenants)
    {
        public Snapshot Read()
        {
            IdentifiedActor actor = actors.Current.RequireIdentifiedActor();
            return new(
                actor.Kind,
                actor.Id,
                actors.Current.Initiator,
                tenants.Current.RequireTenant()
            );
        }
    }

    private sealed record Snapshot(ActorKind Kind, ActorId Id, Actor? Initiator, TenantId Tenant);
}
