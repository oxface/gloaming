namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class KeyedUuid
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TenantId { get; set; }
}
