namespace Gloaming.Samples.Wholesale.Access.Contracts;

/// <summary>
/// The Organizations a deployment admits to workflow messages, worker scheduling and
/// Organization-scoped system operations. The host binds this set from its configuration.
/// </summary>
/// <remarks>
/// Admission compares exact Organization IDs, so case or whitespace variants are refused.
/// This set grants no membership; human operations still require Access admission.
/// </remarks>
public sealed class AdmittedOrganizations
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    /// <summary>Creates the admitted set from one or more distinct Organization IDs.</summary>
    /// <param name="organizationIds">The exact Organization IDs to admit.</param>
    /// <exception cref="ArgumentException">
    /// The set is empty, or an ID is blank, has surrounding whitespace or is repeated.
    /// </exception>
    public AdmittedOrganizations(IEnumerable<string> organizationIds)
    {
        ArgumentNullException.ThrowIfNull(organizationIds);

        var organizations = new List<OrganizationId>();
        foreach (string id in organizationIds)
        {
            var organization = new OrganizationId(id);
            if (id.Trim().Length != id.Length)
                throw new ArgumentException(
                    "Admitted Organization IDs cannot have surrounding whitespace.",
                    nameof(organizationIds)
                );

            if (!_ids.Add(id))
                throw new ArgumentException(
                    "Admitted Organization IDs must be distinct.",
                    nameof(organizationIds)
                );

            organizations.Add(organization);
        }

        if (organizations.Count == 0)
            throw new ArgumentException(
                "Admit at least one Organization.",
                nameof(organizationIds)
            );

        Organizations = organizations.AsReadOnly();
    }

    /// <summary>The admitted Organizations in their configured order.</summary>
    public IReadOnlyList<OrganizationId> Organizations { get; }

    /// <summary>Returns whether the exact Organization ID is admitted.</summary>
    /// <param name="organizationId">An Organization ID from a message or established context.</param>
    public bool Admits(string? organizationId) =>
        organizationId is not null && _ids.Contains(organizationId);
}
