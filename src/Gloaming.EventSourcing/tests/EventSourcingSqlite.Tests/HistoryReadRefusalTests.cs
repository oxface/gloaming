using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// History reads refused before they query.
public sealed class HistoryReadRefusalTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _provider = new(sqlite);

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(3)]
    public async Task VersionBound_OutsideTheObservedStream_IsRejectedBeforeQueryOrDecoding(
        long target
    )
    {
        var (connection, _) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        commands.Commands.Clear();
        var reader = new ObservedDecoder(database);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            reader.ReadAsync(stream, target, Token)
        );
        Assert.Empty(commands.Commands);
        Assert.Equal(0, reader.DecodedCount);
        Assert.Empty(database.ChangeTracker.Entries());
    }

    // The observed stream has two events. The same arguments are refused by the default bodies.
    [Theory]
    [InlineData(true, -1, 1, "beforeVersion")]
    [InlineData(true, 0, 1, "beforeVersion")]
    [InlineData(true, 4, 1, "beforeVersion")]
    [InlineData(true, long.MinValue, 1, "beforeVersion")]
    [InlineData(true, long.MaxValue, 1, "beforeVersion")]
    [InlineData(true, 1, 0, "maxCount")]
    [InlineData(true, 3, 1001, "maxCount")]
    [InlineData(false, -1, 1, "afterVersion")]
    [InlineData(false, 3, 1, "afterVersion")]
    [InlineData(false, long.MaxValue, 1, "afterVersion")]
    [InlineData(false, 2, 0, "maxCount")]
    [InlineData(false, 0, 1001, "maxCount")]
    public async Task PartBoundOrLimit_OutOfItsRange_IsRejectedBeforeQuery(
        bool before,
        long version,
        int maxCount,
        string parameter
    )
    {
        var (connection, _) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        commands.Commands.Clear();
        var reader = new LedgerHistoryReader(database);

        IEventHistoryReader<Movement, LedgerStream>[] readers =
        [
            reader,
            new WholeHistoryReader(reader),
        ];

        foreach (var each in readers)
        {
            var refused = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                before
                    ? each.ReadBeforeAsync(stream, version, maxCount, Token)
                    : each.ReadAfterAsync(stream, version, maxCount, Token)
            );
            Assert.Equal(parameter, refused.ParamName);
        }

        Assert.Empty(commands.Commands);
    }

    [Fact]
    public async Task PartHeader_NullOrWithoutAnEvent_IsRejectedBeforeQuery()
    {
        var (connection, _) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        stream.Version = 0;
        commands.Commands.Clear();
        var reader = new LedgerHistoryReader(database);

        IEventHistoryReader<Movement, LedgerStream>[] readers =
        [
            reader,
            new WholeHistoryReader(reader),
        ];

        foreach (var each in readers)
        {
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                each.ReadBeforeAsync(null!, cancellationToken: Token)
            );
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                each.ReadAfterAsync(null!, 0, cancellationToken: Token)
            );
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                each.ReadBeforeAsync(stream, cancellationToken: Token)
            );
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                each.ReadAfterAsync(stream, 0, cancellationToken: Token)
            );
        }

        Assert.Empty(commands.Commands);
    }

    [Fact]
    public async Task StreamType_OtherThanTheReaders_IsRejectedBeforeQuery()
    {
        var (connection, _) = await SeedAsync(_provider);
        var commands = new CommandTrace();
        await using var database = Open(_provider, connection, commands);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        stream.StreamType = "other";
        commands.Commands.Clear();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LedgerHistoryReader(database).ReadAsync(stream, cancellationToken: Token)
        );
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LedgerHistoryReader(database).ReadBeforeAsync(stream, cancellationToken: Token)
        );
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LedgerHistoryReader(database).ReadAfterAsync(stream, 0, cancellationToken: Token)
        );
        Assert.Empty(commands.Commands);
        Assert.Empty(database.ChangeTracker.Entries());
    }
}
