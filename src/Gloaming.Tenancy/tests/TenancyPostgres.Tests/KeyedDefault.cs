namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class KeyedDefault
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? TenantKey { get; set; }
}
