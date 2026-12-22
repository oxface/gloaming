using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Establishes the admitted tenant before endpoint work, after native authorization.</summary>
public sealed class TenantContextMiddleware
{
    private readonly RequestDelegate _next;
    private readonly TenantEstablishmentMatcherPolicy _routingPolicy;

    /// <summary>Binds the next middleware and requires the tenancy routing guard from application services.</summary>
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

    /// <summary>Resolves consumer admission, establishes immutable tenancy once and invokes the endpoint only when its tenancy requirement is satisfied.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint is not null)
            await EstablishAsync(context, endpoint);

        // Routing downstream, from a misordered UseRouting() or re-executing middleware, would
        // select an endpoint without its own admission; the matcher policy rejects that.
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

        // Consumer services come from the request scope only when an endpoint is selected, and
        // the resolver only when it runs, so unmatched requests and re-executions construct none.
        ITenantContextInitializer initializer =
            context.RequestServices.GetRequiredService<ITenantContextInitializer>();

        TenantRequirement requirement = _routingPolicy.RequirementOf(endpoint);
        // Error handling re-executes the pipeline within the same request. Keep the context
        // the first pass admitted rather than resolving again; the re-executed endpoint's
        // requirement still applies to it.
        if (context.Features.Get<EstablishedTenant>() is { } established)
        {
            if (requirement == TenantRequirement.Required)
                established.Context.RequireTenant();

            // A fresh error scope (CreateScopeForErrors) has its own empty holder; a later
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

        // Resolution may await; admission must still concern the same request principal.
        // Replacing it is a host programming error, not a resolution failure to map to a response.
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

        // Every holder that received the context, compared by reference.
        internal HashSet<ITenantContextInitializer> Holders { get; } =
            new(ReferenceEqualityComparer.Instance);
    }
}
