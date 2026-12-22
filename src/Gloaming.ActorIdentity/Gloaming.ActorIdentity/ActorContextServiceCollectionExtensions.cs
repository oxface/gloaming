using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ActorIdentity;

/// <summary>Native service registration of the operation actor context.</summary>
public static class ActorContextServiceCollectionExtensions
{
    /// <summary>
    /// Registers a scoped <see cref="ActorContextAccessor"/> and resolves
    /// <see cref="IActorContextAccessor"/> and <see cref="IActorContextInitializer"/> to it, so the
    /// context a host initializes in a scope is the one business code reads there.
    /// </summary>
    /// <remarks>Registers no actor resolution; the host initializes each scope. HTTP hosts call the
    /// ASP.NET Core package's registration instead, which includes this one.
    /// <para>Calling this again changes nothing a scope resolves. A host whose scopes must start
    /// initialized, such as a worker that runs every operation as one system actor, registers its own
    /// scoped <see cref="ActorContextAccessor"/> after this call. A later call replaces that
    /// registration.</para></remarks>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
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
