namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed record NoteDetail(string Title, List<NotePart> Parts)
{
    private NoteDetail()
        : this("", []) { }
}
