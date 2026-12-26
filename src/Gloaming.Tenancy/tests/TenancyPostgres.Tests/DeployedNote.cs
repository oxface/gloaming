namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class DeployedNote
{
    public Guid Id { get; set; }
    public string TenantKey { get; set; } = "";
    public string OwnerKey { get; set; } = "";
    public string Body { get; set; } = "";
}
