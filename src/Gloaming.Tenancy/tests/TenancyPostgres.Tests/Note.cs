namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class Note
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Partition { get; set; } = "";
    public string Body { get; set; } = "";
    public int Revision { get; set; }
    public NoteDetail? Detail { get; set; }
    public NoteReview Review { get; set; } = new();
}
