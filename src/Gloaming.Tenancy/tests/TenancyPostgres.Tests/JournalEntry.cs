namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class JournalEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Partition { get; set; } = "";
    public string Text { get; set; } = "";
}
