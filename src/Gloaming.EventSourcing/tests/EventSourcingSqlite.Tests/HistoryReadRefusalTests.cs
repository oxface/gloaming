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
        Assert.Empty(commands.Commands);
        Assert.Empty(database.ChangeTracker.Entries());
    }
}
