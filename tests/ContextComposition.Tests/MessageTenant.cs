namespace Gloaming.ContextCompositionTests;

// The tenant column of a Messaging table, mapped only so that the model selects its policy.
internal abstract class MessageTenant
{
    public Guid MessageId { get; set; }
    public string? TenantKey { get; set; }
}
