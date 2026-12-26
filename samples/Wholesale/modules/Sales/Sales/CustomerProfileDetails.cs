namespace Gloaming.Samples.Wholesale.Sales;

// Sales owns these limits and the single-address profile. This value has no persistence behavior.
internal sealed record CustomerProfileDetails
{
    private CustomerProfileDetails(string displayName, string addressLine)
    {
        DisplayName = displayName;
        AddressLine = addressLine;
    }

    internal string DisplayName { get; }
    internal string AddressLine { get; }

    internal static CustomerProfileDetails Create(string displayName, string addressLine)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(addressLine);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(displayName.Length, 256);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(addressLine.Length, 512);

        return new(displayName, addressLine);
    }
}
