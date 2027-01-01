namespace Gloaming.EventSourcing.EntityFrameworkCore;

// The versions of a part of a stream, fixed by the arguments and the observed header before any row
// is read, so that a missing row at either end shows.
internal readonly record struct HistoryPart(long AfterVersion, long ThroughVersion)
{
    internal const int DefaultPartSize = 100;

    private const int MaxPartSize = 1000;

    internal bool IsEmpty => AfterVersion == ThroughVersion;

    // The last versions before the bound, or through the header's version without one.
    internal static HistoryPart Before(
        IEventStreamRecord observedStream,
        long? beforeVersion,
        int maxCount
    )
    {
        long throughVersion = beforeVersion - 1 ?? observedStream.Version;
        if (beforeVersion < 1 || throughVersion > observedStream.Version)
            throw new ArgumentOutOfRangeException(nameof(beforeVersion));
        RequireMaxCount(maxCount);

        return new(Math.Max(0, throughVersion - maxCount), throughVersion);
    }

    // The first versions after the bound.
    internal static HistoryPart After(
        IEventStreamRecord observedStream,
        long afterVersion,
        int maxCount
    )
    {
        if (afterVersion < 0 || afterVersion > observedStream.Version)
            throw new ArgumentOutOfRangeException(nameof(afterVersion));
        RequireMaxCount(maxCount);

        // Compared as a difference, because a sum could overflow.
        long remaining = observedStream.Version - afterVersion;
        return new(afterVersion, afterVersion + Math.Min(maxCount, remaining));
    }

    private static void RequireMaxCount(int maxCount)
    {
        if (maxCount is < 1 or > MaxPartSize)
            throw new ArgumentOutOfRangeException(nameof(maxCount));
    }
}
