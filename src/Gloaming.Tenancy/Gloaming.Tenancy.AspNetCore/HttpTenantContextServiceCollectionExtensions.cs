using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Registers HTTP tenant establishment with dependency injection.</summary>
public static class HttpTenantContextServiceCollectionExtensions
{
    /// <summary>Registers the scoped tenant context, the HTTP options and the routing
    /// guard.</summary>
    /// <remarks>Call it once, and register a scoped <see cref="IHttpTenantContextResolver"/>
    /// yourself; the other registrations of this class call it for their resolver. An undefined
    /// <see cref="HttpTenantContextOptions.DefaultRequirement"/> fails host startup.</remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the options, or null to keep their defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> is given and the
    /// HTTP tenant context is already registered.</exception>
    public static IServiceCollection AddHttpTenantContext(
        this IServiceCollection services,
        Action<HttpTenantContextOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        // A second callback would overwrite what the first one set. Whether the first call had one
        // is not recorded, so a callback is refused after any earlier registration.
        if (
            configure is not null
            && services.Any(item =>
                !item.IsKeyedService
                && item.ImplementationType == typeof(TenantEstablishmentMatcherPolicy)
            )
        )
            throw new InvalidOperationException(
                $"{typeof(HttpTenantContextOptions)} is already registered; pass configure to the first registration only."
            );

        services.AddTenantContext();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<MatcherPolicy, TenantEstablishmentMatcherPolicy>()
        );
        var options = services.AddOptions<HttpTenantContextOptions>();
        if (configure is not null)
            options.Configure(configure);

        options
            .Validate(
                value => Enum.IsDefined(value.DefaultRequirement),
                "Choose a defined tenant requirement."
            )
            .ValidateOnStart();
        return services;
    }

    /// <summary>Registers HTTP tenant establishment with the application's resolver.</summary>
    /// <remarks>Call it once.</remarks>
    /// <typeparam name="TResolver">Resolves the tenant context of a request.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the options, or null to keep their defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A resolver is already registered, or
    /// <paramref name="configure"/> is given and the HTTP tenant context is already
    /// registered.</exception>
    public static IServiceCollection AddHttpTenantContext<TResolver>(
        this IServiceCollection services,
        Action<HttpTenantContextOptions>? configure = null
    )
        where TResolver : class, IHttpTenantContextResolver
    {
        ArgumentNullException.ThrowIfNull(services);
        AdmitResolver(services);

        services.AddHttpTenantContext(configure);
        services.AddScoped<IHttpTenantContextResolver, TResolver>();
        return services;
    }

    /// <summary>Registers HTTP tenant establishment from a named route value.</summary>
    /// <remarks>Call it once. <typeparamref name="TResolver"/> receives the route value as its
    /// candidate, or null when the request has none. A value that is blank or not a string fails
    /// the request with <see cref="HttpTenantResolutionException"/>.</remarks>
    /// <typeparam name="TResolver">Looks up the candidate's tenant and decides whether the request
    /// may work in it.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="routeValueName">The name of the route value.</param>
    /// <param name="configure">Changes the options, or null to keep their defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="routeValueName"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">A resolver is already registered, or
    /// <paramref name="configure"/> is given and the HTTP tenant context is already
    /// registered.</exception>
    public static IServiceCollection AddRouteTenancy<TResolver>(
        this IServiceCollection services,
        string routeValueName,
        Action<HttpTenantContextOptions>? configure = null
    )
        where TResolver : class, IHttpTenantCandidateResolver
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeValueName);

        return AddCandidateResolution<TResolver>(
            services,
            context => HttpTenantCandidates.FromRoute(context, routeValueName),
            configure
        );
    }

    /// <summary>Registers HTTP tenant establishment from the host's subdomain label.</summary>
    /// <remarks>Call it once. <typeparamref name="TResolver"/> receives the label as its candidate,
    /// or null for the base domain itself. Any other host fails the request with
    /// <see cref="HttpTenantResolutionException"/>. Configure host filtering separately, for
    /// example with
    /// <see cref="HttpTenantHostFilteringOptionsExtensions.UseTenantSubdomainHosts"/>.</remarks>
    /// <typeparam name="TResolver">Looks up the candidate's tenant and decides whether the request
    /// may work in it.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="baseDomain">The base domain, as an ASCII DNS name.</param>
    /// <param name="configure">Changes the options, or null to keep their defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="baseDomain"/> is blank, is an IP address
    /// or is not an ASCII DNS name.</exception>
    /// <exception cref="InvalidOperationException">A resolver is already registered, or
    /// <paramref name="configure"/> is given and the HTTP tenant context is already
    /// registered.</exception>
    public static IServiceCollection AddSubdomainTenancy<TResolver>(
        this IServiceCollection services,
        string baseDomain,
        Action<HttpTenantContextOptions>? configure = null
    )
        where TResolver : class, IHttpTenantCandidateResolver
    {
        ArgumentNullException.ThrowIfNull(services);

        string domain = HttpTenantCandidates.ValidateBaseDomain(baseDomain);
        return AddCandidateResolution<TResolver>(
            services,
            context => HttpTenantCandidates.FromSubdomain(context, domain),
            configure
        );
    }

    private static IServiceCollection AddCandidateResolution<TResolver>(
        IServiceCollection services,
        Func<HttpContext, string?> select,
        Action<HttpTenantContextOptions>? configure
    )
        where TResolver : class, IHttpTenantCandidateResolver
    {
        AdmitResolver(services);

        services.AddHttpTenantContext(configure);
        services.AddScoped<TResolver>();
        services.AddScoped<IHttpTenantContextResolver>(
            provider => new CandidateContextResolver<TResolver>(
                provider.GetRequiredService<TResolver>(),
                select
            )
        );
        return services;
    }

    // Each path registers the one resolver, so a second call would silently win over the first.
    private static void AdmitResolver(IServiceCollection services)
    {
        if (
            services.Any(item =>
                item.ServiceType == typeof(IHttpTenantContextResolver) && !item.IsKeyedService
            )
        )
            throw new InvalidOperationException(
                $"{typeof(IHttpTenantContextResolver)} is already registered; register it once."
            );
    }
}
