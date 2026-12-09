using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Options;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Fails routing when a selected endpoint would run without tenant establishment.</summary>
internal sealed class TenantEstablishmentMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    // Native routing executes short-circuit endpoints when their internal metadata type is
    // present. Learn that type through the public ShortCircuit() convention.
    private static readonly Type ShortCircuitMetadataType = DiscoverShortCircuitMetadataType();

    private readonly TenantRequirement _defaultRequirement;

    public TenantEstablishmentMatcherPolicy(IOptions<HttpTenantContextOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _defaultRequirement = options.Value.DefaultRequirement;
    }

    // Run after policies that replace or invalidate candidates, such as dynamic endpoints.
    public override int Order => int.MaxValue;

    // Every routed endpoint is subject to establishment once tenancy is registered.
    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => true;

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(candidates);

        bool downstream = httpContext.Features.Get<TenantEstablishmentDownstream>() is not null;
        int? selectedScore = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!candidates.IsValidCandidate(i))
                continue;

            Endpoint endpoint = candidates[i].Endpoint;
            if (downstream)
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.DisplayName}' was selected by routing that runs after "
                        + "tenant establishment. Call UseHttpTenantContext() after UseRouting(), "
                        + "UseAuthentication(), UseAuthorization() and any re-executing middleware "
                        + "such as UseExceptionHandler() or UseStatusCodePagesWithReExecute()."
                );

            if (selectedScore is null || candidates[i].Score < selectedScore)
                selectedScore = candidates[i].Score;
        }

        // Native selection takes the lowest score; inspect only the endpoint(s) it can run.
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!candidates.IsValidCandidate(i) || candidates[i].Score != selectedScore)
                continue;

            Endpoint endpoint = candidates[i].Endpoint;
            if (
                RequirementOf(endpoint, _defaultRequirement) == TenantRequirement.Required
                && IsShortCircuit(endpoint)
            )
                throw new InvalidOperationException(
                    $"Endpoint '{endpoint.DisplayName}' requires a tenant but short-circuits "
                        + "routing, so tenant establishment cannot run. Remove ShortCircuit() "
                        + "or declare AllowTenantless()."
                );
        }

        return Task.CompletedTask;
    }

    /// <summary>Selects the most significant endpoint declaration, or the configured default.</summary>
    internal static TenantRequirement RequirementOf(
        Endpoint endpoint,
        TenantRequirement defaultRequirement
    ) =>
        endpoint.Metadata.GetMetadata<TenantRequirementAttribute>()?.Requirement
        ?? defaultRequirement;

    private static bool IsShortCircuit(Endpoint endpoint)
    {
        foreach (object metadata in endpoint.Metadata)
        {
            if (metadata.GetType() == ShortCircuitMetadataType)
                return true;
        }

        return false;
    }

    private static Type DiscoverShortCircuitMetadataType()
    {
        var capture = new MetadataCapture();
        capture.ShortCircuit();
        return capture.Metadata.Single().GetType();
    }

    private sealed class MetadataCapture : IEndpointConventionBuilder
    {
        private readonly RouteEndpointBuilder _builder = new(
            requestDelegate: null,
            RoutePatternFactory.Parse("/"),
            order: 0
        );

        internal IList<object> Metadata => _builder.Metadata;

        public void Add(Action<EndpointBuilder> convention) => convention(_builder);
    }
}

/// <summary>Request feature present while the pipeline downstream of tenant establishment runs.</summary>
internal sealed class TenantEstablishmentDownstream
{
    internal static readonly TenantEstablishmentDownstream Instance = new();

    private TenantEstablishmentDownstream() { }
}
