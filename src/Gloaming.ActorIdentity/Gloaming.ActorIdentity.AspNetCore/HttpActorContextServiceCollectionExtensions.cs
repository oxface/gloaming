using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Registers HTTP actor establishment with dependency injection.</summary>
public static class HttpActorContextServiceCollectionExtensions
{
    /// <summary>Registers the scoped actor context, the resolver and a policy evaluator that
    /// establishes the actor.</summary>
    /// <remarks>Call it once, after registering authentication and authorization. It registers a
    /// transient <c>IPolicyEvaluator</c> around ASP.NET Core's own <c>PolicyEvaluator</c>: an
    /// evaluator registered earlier is not used, and one registered later replaces this
    /// one.</remarks>
    /// <typeparam name="TResolver">Maps an authenticated principal to its actor
    /// context.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">An <see cref="IHttpActorContextResolver"/> is
    /// already registered.</exception>
    public static IServiceCollection AddHttpActorContext<TResolver>(
        this IServiceCollection services
    )
        where TResolver : class, IHttpActorContextResolver
    {
        ArgumentNullException.ThrowIfNull(services);
        if (
            services.Any(item =>
                item.ServiceType == typeof(IHttpActorContextResolver) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                $"{typeof(IHttpActorContextResolver)} is already registered; register it once."
            );

        services.AddActorContext();
        services.AddScoped<IHttpActorContextResolver, TResolver>();
        services.AddTransient<IPolicyEvaluator>(provider => new ActorContextPolicyEvaluator(
            new PolicyEvaluator(provider.GetRequiredService<IAuthorizationService>()),
            provider.GetRequiredService<IHttpActorContextResolver>(),
            provider.GetRequiredService<IActorContextInitializer>()
        ));
        return services;
    }
}
