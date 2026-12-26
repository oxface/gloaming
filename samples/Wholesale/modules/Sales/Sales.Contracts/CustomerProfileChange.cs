namespace Gloaming.Samples.Wholesale.Sales.Contracts;

public sealed record CustomerProfileChange(
    Guid CustomerId,
    Guid AddressId,
    long ExpectedVersion,
    string DisplayName,
    string AddressLine
);
