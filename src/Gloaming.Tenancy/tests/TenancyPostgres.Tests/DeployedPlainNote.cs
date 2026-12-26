namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class DeployedPlainNote
{
    public Guid Id { get; set; }
    public string TenantKey { get; set; } = "";
}
