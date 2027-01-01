using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The parts that an implementation with only ReadAsync returns. The database decides nothing here.
public sealed class DefaultPartReadTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    [Fact]
    public async Task Part_FromAReaderWithOnlyReadAsync_IsThePartOfTheHistoryReader()
    {
        var (connection, _) = await SeedAsync(_provider);
        await using var database = Open(_provider, connection);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        var native = new LedgerHistoryReader(database);
        var whole = new WholeHistoryReader(native);
        IEventHistoryReader<Movement, LedgerStream> reader = whole;

        foreach (int maxCount in new[] { 1, 2, 1000 })
        {
            foreach (long? before in new long?[] { null, 1, 2, 3 })
                Assert.Equal(
                    await native.ReadBeforeAsync(stream, before, maxCount, Token),
                    await reader.ReadBeforeAsync(stream, before, maxCount, Token)
                );

            foreach (long after in new long[] { 0, 1, 2 })
                Assert.Equal(
                    await native.ReadAfterAsync(stream, after, maxCount, Token),
                    await reader.ReadAfterAsync(stream, after, maxCount, Token)
                );
        }

        // It reads through the last version of the part, and nothing for an empty one.
        whole.Calls.Clear();
        await reader.ReadAfterAsync(stream, 0, 1, Token);
        await reader.ReadBeforeAsync(stream, 1, cancellationToken: Token);
        await reader.ReadAfterAsync(stream, 2, cancellationToken: Token);
        Assert.Equal([1L], whole.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyPart_WithACancelledToken_ThrowsTheCancellationOfThatToken(
        bool defaultBody
    )
    {
        var (connection, _) = await SeedAsync(_provider);
        await using var database = Open(_provider, connection);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        var native = new LedgerHistoryReader(database);
        IEventHistoryReader<Movement, LedgerStream> reader = defaultBody
            ? new WholeHistoryReader(native)
            : native;
        var cancelled = new CancellationToken(canceled: true);

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAfterAsync(stream, stream.Version, cancellationToken: cancelled)
        );

        Assert.Equal(cancelled, thrown.CancellationToken);
    }
}
