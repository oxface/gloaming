using Gloaming.Samples.Wholesale.Sales.Contracts;

namespace Gloaming.Samples.Wholesale.Sales;

// A complete immutable candidate needs no pending-event bookkeeping in this state-stored model.
internal sealed class CustomerProfileAggregate
{
    private CustomerProfileAggregate(
        Guid customerId,
        Guid addressId,
        string code,
        long version,
        CustomerProfileDetails details
    )
    {
        ArgumentOutOfRangeException.ThrowIfEqual(customerId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(addressId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(code.Length, 128);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        ArgumentNullException.ThrowIfNull(details);

        CustomerId = customerId;
        AddressId = addressId;
        Code = code;
        Version = version;
        Details = details;
    }

    internal Guid CustomerId { get; }
    internal Guid AddressId { get; }
    internal string Code { get; }
    internal long Version { get; }
    internal CustomerProfileDetails Details { get; }

    internal static CustomerProfileAggregate Create(
        Guid customerId,
        Guid addressId,
        string code,
        CustomerProfileDetails details
    ) => new(customerId, addressId, code, 1, details);

    internal static CustomerProfileAggregate FromState(CustomerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return new(
            profile.CustomerId,
            profile.AddressId,
            profile.Code,
            profile.Version,
            CustomerProfileDetails.Create(profile.DisplayName, profile.AddressLine)
        );
    }

    internal CustomerProfileAggregate Change(CustomerProfileDetails details) =>
        new(CustomerId, AddressId, Code, checked(Version + 1), details);

    internal CustomerProfile ToProfile() =>
        new(CustomerId, AddressId, Code, Details.DisplayName, Details.AddressLine, Version);
}
