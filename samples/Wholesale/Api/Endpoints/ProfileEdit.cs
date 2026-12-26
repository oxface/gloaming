namespace Gloaming.Samples.Wholesale.Api.Endpoints;

public sealed record ProfileEdit(
    Guid AddressId,
    long ExpectedVersion,
    string DisplayName,
    string AddressLine
);
