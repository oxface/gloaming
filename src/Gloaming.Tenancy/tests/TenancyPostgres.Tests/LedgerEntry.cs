namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class LedgerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid Owner { get; set; }
    public string Body { get; set; } = "";
}
