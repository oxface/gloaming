namespace Gloaming.EventSourcing.EntityFrameworkCore;

internal sealed record EncodedBatch<TStoredEventRecord>(
    TStoredEventRecord[] Rows,
    long NextVersion,
    DateTimeOffset RecordedAt
);
