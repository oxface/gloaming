using Microsoft.AspNetCore.HostFiltering;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Configures ASP.NET Core host filtering for tenant subdomains.</summary>
/// <remarks>Host filtering establishes no tenant.</remarks>
public static class HttpTenantHostFilteringOptionsExtensions
{
    /// <summary>Replaces the allowed hosts with the base domain and its subdomains.</summary>
    /// <remarks>The list includes the forms with a terminal dot. Other options and the proxy
    /// configuration stay the application's.</remarks>
    /// <param name="options">The host filtering options to change.</param>
    /// <param name="baseDomain">The base domain, as an ASCII DNS name.</param>
    /// <returns>The same options, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="baseDomain"/> is blank, is an IP address
    /// or is not an ASCII DNS name.</exception>
    public static HostFilteringOptions UseTenantSubdomainHosts(
        this HostFilteringOptions options,
        string baseDomain
    )
    {
        ArgumentNullException.ThrowIfNull(options);

        string domain = HttpTenantCandidates.ValidateBaseDomain(baseDomain);
        options.AllowedHosts = [domain, "*." + domain, domain + ".", "*." + domain + "."];

        return options;
    }
}
