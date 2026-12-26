namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record CustomerProfile(
    Guid CustomerId,
    Guid AddressId,
    string Code,
    string DisplayName,
    string AddressLine,
    long Version
);
