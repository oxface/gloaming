namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class KeyedPartition
{
    public string TenantKey { get; set; } = null!;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Body { get; set; } = "";
}
