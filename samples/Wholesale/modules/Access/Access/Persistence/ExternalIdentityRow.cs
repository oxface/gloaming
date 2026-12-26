namespace Gloaming.Samples.Wholesale.Access.Persistence;

internal sealed class ExternalIdentityRow
{
    public required string Issuer { get; init; }
    public required string Subject { get; init; }
    public required string UserId { get; init; }
}
