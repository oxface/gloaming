namespace Gloaming.Tenancy;

/// <summary>An application's key for one tenant, kept and compared exactly.</summary>
public sealed record TenantId
{
    /// <summary>Creates a tenant key.</summary>
    /// <param name="value">The key, stored as given: it is not trimmed, parsed or
    /// case-converted.</param>
    /// <exception cref="ArgumentException"><paramref name="value"/> is null or blank.</exception>
    public TenantId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        Value = value;
    }

    /// <summary>The key as the application gave it; equality is ordinal.</summary>
    public string Value { get; }
}
