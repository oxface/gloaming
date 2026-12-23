using Gloaming.Tenancy.AspNetCore;

namespace Gloaming.Samples.Wholesale.Api.HttpIntegration;

// The host-owned selection preset explicitly binds the Organization admission resolver.
public static class OrganizationTenancyExtensions
{
    public static IServiceCollection AddOrganizationTenancyFromRoute(
        this IServiceCollection services,
        string routeValueName
    )
    {
        return services.AddRouteTenancy<OrganizationTenantResolver>(routeValueName);
    }
}
