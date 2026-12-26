namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class LedgerAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? TenantKey { get; set; }
    public string Action { get; set; } = "";
}
