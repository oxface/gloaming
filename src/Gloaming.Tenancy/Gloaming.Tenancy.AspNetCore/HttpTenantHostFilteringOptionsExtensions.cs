using Microsoft.AspNetCore.HostFiltering;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Opt-in configuration for native host filtering. This performs no tenant admission.</summary>
public static class HttpTenantHostFilteringOptionsExtensions
{
    /// <summary>
    /// Replaces the allowed-host list with the validated base domain and its subdomains,
    /// including terminal-dot forms. Other native options and proxy configuration remain consumer-owned.
    /// </summary>
    /// <param name="options">The host filtering options to change.</param>
    /// <param name="baseDomain">The base domain, as an ASCII DNS name.</param>
    /// <returns>The same options.</returns>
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
