namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class DeployedAccount
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
}
