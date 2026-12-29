namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Overrides the default tenant requirement on a controller, action or endpoint.</summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Method,
    AllowMultiple = false,
    Inherited = true
)]
public sealed class TenantRequirementAttribute : Attribute
{
    /// <summary>Declares the endpoint's tenant requirement.</summary>
    /// <param name="requirement">The requirement; authorization policies are independent of
    /// it.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="requirement"/> is not a
    /// defined value.</exception>
    public TenantRequirementAttribute(TenantRequirement requirement)
    {
        if (!Enum.IsDefined(requirement))
            throw new ArgumentOutOfRangeException(nameof(requirement));

        Requirement = requirement;
    }

    /// <summary>The declared requirement.</summary>
    public TenantRequirement Requirement { get; }
}
