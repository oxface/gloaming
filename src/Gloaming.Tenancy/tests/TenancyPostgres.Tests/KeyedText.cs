namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class KeyedText
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? TenantKey { get; set; }
    public string Body { get; set; } = "";
}
