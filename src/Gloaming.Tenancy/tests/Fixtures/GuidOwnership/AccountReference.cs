namespace GuidOwnershipConsumer;

public sealed class AccountReference
{
    public Guid Id { get; set; }
    public Guid WorkspaceKey { get; set; }
    public required string Label { get; set; }
    public bool Archived { get; set; }
}
