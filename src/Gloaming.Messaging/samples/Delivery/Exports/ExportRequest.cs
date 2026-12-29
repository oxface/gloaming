namespace Gloaming.Samples.Messaging.Exports;

public sealed class ExportRequest
{
    private ExportRequest() { }

    public Guid Id { get; private set; }
    public int Pages { get; private set; }
    public long Version { get; private set; }
    public bool Submitted { get; private set; }

    public static ExportRequest Create(Guid id, int pages)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(pages);

        return new()
        {
            Id = id,
            Pages = pages,
            Version = 1,
        };
    }

    internal bool TrySubmit()
    {
        if (Submitted || Pages == 0)
            return false;

        Submitted = true;
        Version++;
        return true;
    }
}
