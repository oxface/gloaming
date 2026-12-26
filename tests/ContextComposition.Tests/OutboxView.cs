namespace Gloaming.ContextCompositionTests;

// A consumer read view of the outbox that selects it for tenant row security. Storage never
// consults it; it only makes the context's model select an RLS table, so UseRls runs its setup.
internal sealed class OutboxView
{
    public Guid MessageId { get; set; }
    public string? TenantKey { get; set; }
}
