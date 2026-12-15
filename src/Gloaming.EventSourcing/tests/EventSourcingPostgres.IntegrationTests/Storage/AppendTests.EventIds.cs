using Microsoft.EntityFrameworkCore;
using StoredEventRecord = Gloaming.EventSourcing.EntityFrameworkCore.StoredEventRecord;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests.Storage;

public sealed partial class AppendTests
{
    // Version 7 ids lead with their recorded millisecond, so the append-only primary key index
    // grows at its end instead of taking random inserts.
    [Fact]
    public async Task AppendedEventIdsAreVersion7AtTheirRecordedTime()
    {
        var (connection, _) = await RebuildConsumer.SeedAsync(postgres);
        await using var database = RebuildConsumer.Open(connection);

        var events = await database.Set<StoredEventRecord>().AsNoTracking().ToArrayAsync(Token);

        Assert.Equal(2, events.Length);
        Assert.All(events, row =>
        {
            Assert.Equal(7, row.EventId.Version);
            byte[] bytes = row.EventId.ToByteArray(bigEndian: true);
            long milliseconds = 0;
            for (int index = 0; index < 6; index++)
                milliseconds = (milliseconds << 8) | bytes[index];
            Assert.Equal(row.RecordedAt.ToUnixTimeMilliseconds(), milliseconds);
        });
    }
}
