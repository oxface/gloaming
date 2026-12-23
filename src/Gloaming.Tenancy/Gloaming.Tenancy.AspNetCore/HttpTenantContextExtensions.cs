using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Explicit service and pipeline setup for HTTP tenant establishment.</summary>
public static class HttpTenantContextExtensions
{
    /// <summary>
    /// Registers the scoped tenant holder, validated HTTP options and the routing guard.
    /// Call once, instead of a preset, and register a scoped <see cref="IHttpTenantContextResolver"/>.
    /// </summary>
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

    /// <summary>Registers one scoped holder and resolver, plus validated native options. Call once.</summary>
    /// <exception cref="InvalidOperationException">A resolver is already registered, or
    /// <paramref name="configure"/> is given and the HTTP tenant context is.</exception>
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

    /// <summary>Registers named route selection and a scoped consumer lookup/admission resolver. Call once.</summary>
    /// <exception cref="InvalidOperationException">A resolver is already registered, or
    /// <paramref name="configure"/> is given and the HTTP tenant context is.</exception>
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

    /// <summary>Registers one-label subdomain selection and consumer lookup/admission. Host filtering is separately configured.</summary>
    /// <exception cref="InvalidOperationException">A resolver is already registered, or
    /// <paramref name="configure"/> is given and the HTTP tenant context is.</exception>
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

    private sealed class CandidateContextResolver<TResolver>(
        TResolver resolver,
        Func<HttpContext, string?> select
    ) : IHttpTenantContextResolver
        where TResolver : class, IHttpTenantCandidateResolver
    {
        public ValueTask<TenantContext?> ResolveAsync(
            HttpContext httpContext,
            CancellationToken cancellationToken
        ) => resolver.ResolveAsync(select(httpContext), httpContext, cancellationToken);
    }

    /// <summary>Adds tenant establishment after native authorization and any actor completion.</summary>
    public static IApplicationBuilder UseHttpTenantContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<TenantContextMiddleware>();
    }

    /// <summary>Requires a selected tenant independently of native authorization policies.</summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantRequirementAttribute(TenantRequirement.Required));

    /// <summary>Permits explicit tenantless execution while retaining a successfully selected tenant.</summary>
    public static TBuilder AllowTenantless<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new TenantRequirementAttribute(TenantRequirement.TenantlessAllowed));
}
