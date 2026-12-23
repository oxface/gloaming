using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>Explicit registration and pipeline setup for HTTP actor establishment.</summary>
public static class HttpActorContextExtensions
{
    /// <summary>
    /// Registers the scoped actor holder, resolver and wrapper around the native policy evaluator.
    /// Call once after registering native authentication and authorization.
    /// </summary>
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

    /// <summary>
    /// Completes actor establishment after UseAuthorization and before endpoints execute.
    /// Requires AddHttpActorContext or equivalent explicit service registration.
    /// </summary>
    public static IApplicationBuilder UseHttpActorContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<ActorContextMiddleware>();
    }
}
