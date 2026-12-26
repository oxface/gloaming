namespace Gloaming.Samples.Wholesale.Sales;

internal sealed class CustomerRow
{
    public Guid Id { get; set; }
    public required string OrganizationKey { get; set; }
    public required string Code { get; set; }
    public required string DisplayName { get; set; }
    public long Version { get; set; } = 1;
}
