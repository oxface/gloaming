namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class NoteReview
{
    public string Summary { get; set; } = "Unreviewed";
    public ReviewNotes Notes { get; set; } = new();
}
