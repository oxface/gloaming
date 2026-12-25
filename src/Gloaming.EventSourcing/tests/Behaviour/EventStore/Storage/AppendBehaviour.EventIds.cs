using Microsoft.EntityFrameworkCore;
using StoredEventRecord = Gloaming.EventSourcing.EntityFrameworkCore.StoredEventRecord;

namespace Gloaming.EventSourcing.EventStoreBehaviour.Storage;

public abstract partial class AppendBehaviour
{
    // Version 7 ids lead with their recorded millisecond, so on PostgreSQL and SQLite new ids land
    // near each other in the primary key index; SQL Server sorts a uniqueidentifier by its last
    // six bytes first, which are random. The proof checks the ids, not their index placement.
    [Fact]
    public async Task EventIds_OfAppendedEvents_AreVersion7AtTheRecordedTime()
    {
        var (connection, _) = await RebuildConsumer.SeedAsync(Provider);
        await using var database = RebuildConsumer.Open(Provider, connection);

        var events = await database.Set<StoredEventRecord>().AsNoTracking().ToArrayAsync(Token);

        Assert.Equal(2, events.Length);
        Assert.All(events, row => AssertVersion7At(row.EventId, row.RecordedAt));
    }

    // Only the recorded time must be at or after the Unix epoch. A clock before it still appends
    // to a stream recorded later, because the append then records the stream's UpdatedAt.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, -1)]
    public async Task Append_WithARecordedTimeAtOrAfterTheUnixEpoch_Commits(
        bool existing,
        int clockMilliseconds
    )
    {
        var (connection, seeded) = await RebuildConsumer.SeedAsync(Provider);
        Guid id = existing ? seeded : Guid.NewGuid();
        await using var database = RebuildConsumer.Open(Provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var clock = new CounterClock
        {
            Now = DateTimeOffset.UnixEpoch.AddMilliseconds(clockMilliseconds),
        };
        var store = new LedgerStore(database, clock: clock);
        var ledger = await store.GetForWritingAsync(id, cancellationToken: Token);
        if (existing)
            ledger!.Move(1);
        else
            ledger = Ledger.Create(id);

        var result = await store.AppendAsync(ledger, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);

        DateTimeOffset expected = existing
            ? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            : DateTimeOffset.UnixEpoch;
        Assert.Equal(expected, result.RecordedAt);
        await RebuildConsumer.AssertCommittedAsync(
            Provider,
            connection,
            id,
            existing ? 16 : 10,
            existing ? 3 : 1
        );
        await using var read = RebuildConsumer.Open(Provider, connection);
        var row = await read.Set<StoredEventRecord>()
            .SingleAsync(
                item => item.StreamId == id && item.StreamVersion == result.Version,
                Token
            );
        Assert.Equal(expected, row.RecordedAt);
        AssertVersion7At(row.EventId, expected);
    }

    private static void AssertVersion7At(Guid id, DateTimeOffset recordedAt)
    {
        Assert.Equal(7, id.Version);
        byte[] bytes = id.ToByteArray(bigEndian: true);
        long milliseconds = 0;
        for (int index = 0; index < 6; index++)
            milliseconds = (milliseconds << 8) | bytes[index];

        Assert.Equal(recordedAt.ToUnixTimeMilliseconds(), milliseconds);
    }
}
