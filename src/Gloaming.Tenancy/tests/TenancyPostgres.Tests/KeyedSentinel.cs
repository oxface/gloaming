namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class KeyedSentinel
{
    internal const string Unset = "unset";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? TenantKey { get; set; } = Unset;
}
