using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ActorIdentity;

/// <summary>Registers the actor context of an operation scope with dependency injection.</summary>
public static class ActorContextServiceCollectionExtensions
{
    /// <summary>Registers a scoped <see cref="ActorContextAccessor"/> as the scope's
    /// <see cref="IActorContextAccessor"/> and <see cref="IActorContextInitializer"/>.</summary>
    /// <remarks>
    /// <para>The context that the host initializes in a scope is the one that business code reads
    /// there. It registers no actor resolution; the host initializes each scope. HTTP hosts call
    /// the ASP.NET Core package's registration instead, which includes this one.</para>
    /// <para>A host whose scopes must start initialized, such as a worker that runs every operation
    /// as one system actor, registers its own scoped <see cref="ActorContextAccessor"/> after this
    /// call. A later call replaces that registration; without one in between, a second call changes
    /// nothing that a scope resolves.</para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddActorContext(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<ActorContextAccessor>();
        services.AddScoped<IActorContextAccessor>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        services.AddScoped<IActorContextInitializer>(provider =>
            provider.GetRequiredService<ActorContextAccessor>()
        );
        return services;
    }
}
