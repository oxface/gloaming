namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class DeployedHistory
{
    public Guid Id { get; set; }
    public string? TenantKey { get; set; }
}
