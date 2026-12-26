using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Establishes the request's tenant context after authorization and before the
/// endpoint.</summary>
public sealed class TenantContextMiddleware
{
    private readonly RequestDelegate _next;
    private readonly TenantEstablishmentMatcherPolicy _routingPolicy;

    /// <summary>Creates the middleware, which requires the tenancy routing guard.</summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    /// <param name="matcherPolicies">The application's matcher policies, among them the routing
    /// guard.</param>
    /// <exception cref="InvalidOperationException">No tenancy routing guard is registered.</exception>
    public TenantContextMiddleware(RequestDelegate next, IEnumerable<MatcherPolicy> matcherPolicies)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        ArgumentNullException.ThrowIfNull(matcherPolicies);

        _routingPolicy = matcherPolicies.OfType<TenantEstablishmentMatcherPolicy>().FirstOrDefault()
            ?? throw new InvalidOperationException(
                "HTTP tenant establishment requires the tenancy routing guard. "
                    + "Call AddHttpTenantContext() or a tenancy registration preset before building the host."
            );
    }

    /// <summary>Establishes the tenant context for the request's endpoint, then calls the next
    /// middleware.</summary>
    /// <remarks>A request without a selected endpoint gets no tenant context. A re-execution of the
    /// pipeline keeps the context of the first pass.</remarks>
    /// <param name="context">The request.</param>
    /// <returns>A task that completes when the rest of the pipeline has.</returns>
    /// <exception cref="HttpTenantResolutionException">The candidate is invalid, or the resolver
    /// returned null.</exception>
    /// <exception cref="TenantRequiredException">The endpoint requires a tenant and the context is
    /// tenantless.</exception>
    /// <exception cref="InvalidOperationException">A required registration is missing, the resolver
    /// replaced the request principal, the scope's context was already initialized elsewhere, or
    /// routing after this middleware selected an endpoint.</exception>
    /// <exception cref="OperationCanceledException">The request was aborted.</exception>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint is not null)
            await EstablishAsync(context, endpoint);

        // Routing downstream, from a misordered UseRouting() or re-executing middleware, would
        // select an endpoint without its own establishment; the matcher policy rejects that.
        var previous = context.Features.Get<TenantEstablishmentDownstream>();
        context.Features.Set(TenantEstablishmentDownstream.Instance);
        try
        {
            await _next(context);
        }
        finally
        {
            context.Features.Set(previous);
        }
    }

    private async Task EstablishAsync(HttpContext context, Endpoint endpoint)
    {
        CancellationToken cancellationToken = context.RequestAborted;
        cancellationToken.ThrowIfCancellationRequested();

        // The application's services come from the request scope only when an endpoint is selected,
        // and the resolver only when it runs: an unmatched request constructs none, and a
        // re-execution no resolver.
        ITenantContextInitializer initializer =
            context.RequestServices.GetRequiredService<ITenantContextInitializer>();

        TenantRequirement requirement = _routingPolicy.RequirementOf(endpoint);
        // Error handling re-executes the pipeline within the same request. Keep the first pass's
        // context rather than resolving again; the re-executed endpoint's requirement still
        // applies.
        if (context.Features.Get<EstablishedTenant>() is { } established)
        {
            if (requirement == TenantRequirement.Required)
                established.Context.RequireTenant();

            // A fresh error scope (CreateScopeForErrors) has its own empty accessor; a later
            // re-execution in that scope finds it already initialized.
            if (!established.Holders.Contains(initializer))
            {
                initializer.Initialize(established.Context);
                established.Holders.Add(initializer);
            }

            return;
        }

        IHttpTenantContextResolver resolver =
            context.RequestServices.GetRequiredService<IHttpTenantContextResolver>();
        ClaimsPrincipal principal = context.User;
        TenantContext? resolved = await resolver.ResolveAsync(context, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Resolution may await, and the decision must still concern the same principal. Replacing
        // it is a programming error of the host, not a resolution failure to map to a response.
        if (!ReferenceEquals(principal, context.User))
            throw new InvalidOperationException(
                "Tenant resolution must not replace the request principal."
            );

        TenantContext tenant = resolved
            ?? throw new HttpTenantResolutionException(
                "The request could not be resolved to an admitted tenant context."
            );
        if (requirement == TenantRequirement.Required)
            tenant.RequireTenant();

        initializer.Initialize(tenant);
        var record = new EstablishedTenant(tenant);
        record.Holders.Add(initializer);
        context.Features.Set(record);
    }

    private sealed class EstablishedTenant(TenantContext context)
    {
        internal TenantContext Context { get; } = context;

        // Every initializer that received the context, compared by reference.
        internal HashSet<ITenantContextInitializer> Holders { get; } =
            new(ReferenceEqualityComparer.Instance);
    }
}
