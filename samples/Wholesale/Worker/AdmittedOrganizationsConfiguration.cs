using Gloaming.Samples.Wholesale.Access.Contracts;
using Microsoft.Extensions.Configuration;

namespace Gloaming.Samples.Wholesale.Worker;

/// <summary>Binds the deployment's admitted Organizations from the host configuration.</summary>
public static class AdmittedOrganizationsConfiguration
{
    /// <summary>The configuration array, such as <c>AdmittedOrganizations__0=wholesale-alpha</c>.</summary>
    public const string Section = "AdmittedOrganizations";

    /// <summary>The setting that selects one admitted Organization for an operator role.</summary>
    public const string OrganizationSetting = "Organization";

    /// <summary>Reads the configured set; a missing or empty section is refused.</summary>
    /// <param name="configuration">The host configuration.</param>
    /// <exception cref="InvalidOperationException">No Organization is configured.</exception>
    /// <exception cref="ArgumentException">A configured Organization ID is invalid.</exception>
    public static AdmittedOrganizations Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string[] organizations = configuration.GetSection(Section).Get<string[]>() ?? [];
        if (organizations.Length == 0)
            throw new InvalidOperationException("Configure " + Section + ".");

        return new(organizations);
    }

    /// <summary>
    /// Selects an operator role's Organization from <see cref="OrganizationSetting"/>, or the
    /// first admitted Organization when the setting is absent.
    /// </summary>
    /// <param name="configuration">The host configuration.</param>
    /// <param name="organizations">The deployment's admitted Organizations.</param>
    /// <exception cref="InvalidOperationException">The selected Organization is not admitted.</exception>
    public static OrganizationId SelectOrganization(
        IConfiguration configuration,
        AdmittedOrganizations organizations
    )
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(organizations);

        string? selected = configuration[OrganizationSetting];
        if (selected is null)
            return organizations.Organizations[0];

        if (!organizations.Admits(selected))
            throw new InvalidOperationException(
                "Select an " + OrganizationSetting + " from " + Section + "."
            );

        return new(selected);
    }
}
