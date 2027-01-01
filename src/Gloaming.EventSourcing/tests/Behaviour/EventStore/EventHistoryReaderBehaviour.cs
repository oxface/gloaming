using System.Text.Json;
using Gloaming.Events.History;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public abstract class EventHistoryReaderBehaviour(TestDatabase provider)
{
    [Fact]
    public async Task History_ReadFullyOrToAnEarlierVersion_IsOrderedWithoutTrackingOrWriting()
    {
        var (connection, id) = await SeedAsync(provider);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        var stream = await ObserveAsync(database, id);
        commands.Commands.Clear();
        var reader = new LedgerHistoryReader(database);

        var full = await reader.ReadAsync(stream, cancellationToken: Token);
        var earlier = await reader.ReadAsync(stream, 1, Token);

        Assert.Equal([10, 5], full.Select(item => item.Event.Amount));
        Assert.Equal([1L, 2L], full.Select(item => item.StreamVersion));
        Assert.Equal(10, Assert.Single(earlier).Event.Amount);
        Assert.All(full, item => Assert.Equal(stream.UpdatedAt, item.RecordedAt));
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.Equal(2, commands.Commands.Count);
        Assert.All(commands.Commands, sql =>
        {
            Assert.StartsWith("SELECT", sql, StringComparison.Ordinal);
            Assert.Contains("ORDER BY", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("event_streams", sql, StringComparison.Ordinal);
        });
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task History_OfAnEarlierObservedStream_ExcludesALaterAppend()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        var stream = await ObserveAsync(database, id);
        await AppendAsync(connection, id, 4);

        var reader = new LedgerHistoryReader(database);
        var captured = await reader.ReadAsync(stream, cancellationToken: Token);
        var fresh = await reader.ReadAsync(
            await ObserveAsync(database, id),
            cancellationToken: Token
        );

        Assert.Equal(15, captured.Sum(item => item.Event.Amount));
        Assert.Equal(19, fresh.Sum(item => item.Event.Amount));
        Assert.Equal([1L, 2L], captured.Select(item => item.StreamVersion));
        Assert.Equal([1L, 2L, 3L], fresh.Select(item => item.StreamVersion));
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task History_MissingItsFirstMiddleOrLastEvent_IsRejectedAsCorruptBeforeDecoding(
        long missingPosition
    )
    {
        var (connection, id) = await SeedAsync(provider);
        await AppendAsync(connection, id, 4);
        await ExecuteAsync(
            provider,
            connection,
            $"DELETE FROM {LedgerTable(provider, "events")} WHERE stream_version = {missingPosition}"
        );
        await using var database = Open(provider, connection);
        var reader = new ObservedDecoder(database);
        var stream = await ObserveAsync(database, id);

        await Assert.ThrowsAsync<EventHistoryException>(() =>
            reader.ReadAsync(stream, cancellationToken: Token)
        );
        Assert.Equal(0, reader.DecodedCount);
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData("creation")]
    [InlineData("end")]
    [InlineData("outside")]
    [InlineData("regression")]
    public async Task History_WithInconsistentTimestamps_IsRejectedAsCorruptBeforeDecoding(
        string damage
    )
    {
        var (connection, id) = await SeedAsync(provider);
        await AppendAsync(connection, id, 4);
        string events = LedgerTable(provider, "events");
        string streams = LedgerTable(provider, "event_streams");
        string createdAt = provider.AddSecondsSql("created_at", -1);
        string updatedAt = provider.AddSecondsSql("updated_at", 1);
        string[] sql = damage switch
        {
            "creation" => [$"UPDATE {streams} SET created_at = {createdAt}"],
            "end" => [$"UPDATE {streams} SET updated_at = {updatedAt}"],
            "outside" =>
            [
                $"UPDATE {events} SET recorded_at = {provider.AddSecondsSql("recorded_at", 1)} WHERE stream_version >= 2",
            ],
            _ =>
            [
                $"UPDATE {events} SET recorded_at = {provider.AddSecondsSql("recorded_at", 2)} WHERE stream_version = 2",
                $"UPDATE {events} SET recorded_at = {provider.AddSecondsSql("recorded_at", 1)} WHERE stream_version = 3",
                $"UPDATE {streams} SET updated_at = {updatedAt}",
            ],
        };
        await ExecuteAsync(provider, connection, sql);
        await using var database = Open(provider, connection);
        var reader = new ObservedDecoder(database);
        var stream = await ObserveAsync(database, id);

        if (damage == "regression")
            await Assert.ThrowsAsync<EventHistoryException>(() =>
                reader.ReadAsync(stream, cancellationToken: Token)
            );
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reader.ReadAsync(stream, cancellationToken: Token)
            );
        Assert.Equal(0, reader.DecodedCount);
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Parts_ReadInBothDirections_CoverEachEventOnceInAscendingOrder()
    {
        var (connection, id) = await SeedAsync(provider);
        await AppendAsync(connection, id, 4, 3, 2);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        var stream = await ObserveAsync(database, id);
        commands.Commands.Clear();
        var reader = new ObservedDecoder(database);

        var newest = await reader.ReadBeforeAsync(stream, maxCount: 2, cancellationToken: Token);
        var middle = await reader.ReadBeforeAsync(stream, newest[0].StreamVersion, 2, Token);
        var oldest = await reader.ReadBeforeAsync(stream, middle[0].StreamVersion, 2, Token);
        var first = await reader.ReadAfterAsync(stream, 0, 2, Token);
        var second = await reader.ReadAfterAsync(stream, first[^1].StreamVersion, 2, Token);
        var last = await reader.ReadAfterAsync(stream, second[^1].StreamVersion, 2, Token);

        Assert.Equal([(4L, 3), (5L, 2)], Shown(newest));
        Assert.Equal([(2L, 5), (3L, 4)], Shown(middle));
        Assert.Equal([(1L, 10)], Shown(oldest));
        Assert.Equal([(1L, 10), (2L, 5)], Shown(first));
        Assert.Equal([(3L, 4), (4L, 3)], Shown(second));
        Assert.Equal([(5L, 2)], Shown(last));
        // The event before a part is read, but not decoded.
        Assert.Equal(10, reader.DecodedCount);
        Assert.Equal(6, commands.Commands.Count);
        Assert.All(commands.Commands, sql => AssertSelectsWithBothBounds(database, sql));
        Assert.Empty(database.ChangeTracker.Entries());

        static IEnumerable<(long, int)> Shown(IReadOnlyList<ReplayedEvent<Movement>> part) =>
            part.Select(item => (item.StreamVersion, item.Event.Amount));
    }

    [Fact]
    public async Task Part_BeforeTheFirstOrAfterTheLastEvent_IsEmptyWithoutAQuery()
    {
        var (connection, id) = await SeedAsync(provider);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        var stream = await ObserveAsync(database, id);
        commands.Commands.Clear();
        var reader = new LedgerHistoryReader(database);

        Assert.Empty(await reader.ReadBeforeAsync(stream, 1, cancellationToken: Token));
        Assert.Empty(await reader.ReadAfterAsync(stream, stream.Version, cancellationToken: Token));
        Assert.Empty(commands.Commands);
    }

    [Fact]
    public async Task Parts_WithAnAppendBetweenTwoReads_IncludeItOnlyWithTheNewHeader()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        var stream = await ObserveAsync(database, id);
        await AppendAsync(connection, id, 4);
        var reader = new LedgerHistoryReader(database);

        var latest = await reader.ReadBeforeAsync(stream, cancellationToken: Token);
        var following = await reader.ReadAfterAsync(stream, 0, cancellationToken: Token);
        var added = await reader.ReadAfterAsync(
            await ObserveAsync(database, id),
            latest[^1].StreamVersion,
            cancellationToken: Token
        );

        Assert.Equal([1L, 2L], latest.Select(item => item.StreamVersion));
        Assert.Equal([1L, 2L], following.Select(item => item.StreamVersion));
        var appended = Assert.Single(added);
        Assert.Equal(3, appended.StreamVersion);
        Assert.Equal(4, appended.Event.Amount);
    }

    // The part holds versions 3 to 5 of 6, so version 2 is the event directly before it.
    [Theory]
    [InlineData("= 2")]
    [InlineData("= 3")]
    [InlineData("= 4")]
    [InlineData("= 5")]
    [InlineData(">= 1")]
    public async Task Part_MissingAnEventOfItsOwnOrTheOneBefore_IsRejectedBeforeDecoding(
        string missing
    )
    {
        var (connection, id) = await SeedSixAsync();
        await ExecuteAsync(
            provider,
            connection,
            $"DELETE FROM {LedgerTable(provider, "events")} WHERE stream_version {missing}"
        );
        await using var database = Open(provider, connection);
        var reader = new ObservedDecoder(database);
        var stream = await ObserveAsync(database, id);

        await Assert.ThrowsAsync<EventHistoryException>(() =>
            reader.ReadBeforeAsync(stream, 6, 3, Token)
        );
        await Assert.ThrowsAsync<EventHistoryException>(() =>
            reader.ReadAfterAsync(stream, 2, 3, Token)
        );
        Assert.Equal(0, reader.DecodedCount);
    }

    [Fact]
    public async Task Part_WithEventsMissingFurtherAway_IsReturned()
    {
        var (connection, id) = await SeedSixAsync();
        await ExecuteAsync(
            provider,
            connection,
            $"DELETE FROM {LedgerTable(provider, "events")} WHERE stream_version IN (1, 6)"
        );
        await using var database = Open(provider, connection);
        var reader = new LedgerHistoryReader(database);
        var stream = await ObserveAsync(database, id);

        var before = await reader.ReadBeforeAsync(stream, 6, 3, Token);
        var after = await reader.ReadAfterAsync(stream, 2, 3, Token);

        Assert.Equal([3L, 4L, 5L], before.Select(item => item.StreamVersion));
        Assert.Equal([3L, 4L, 5L], after.Select(item => item.StreamVersion));
    }

    // Every event and the header have one time. The case moves the time of one event, and the end of
    // the header with the last event, so that only the named rule is broken.
    [Theory]
    [InlineData("regression within", 4, 2, typeof(EventHistoryException))]
    [InlineData("regression before", 2, 2, typeof(EventHistoryException))]
    [InlineData("before the header", 2, -2, typeof(InvalidDataException))]
    [InlineData("after the header", 5, 20, typeof(InvalidDataException))]
    public async Task Part_WithATimeThatGoesBackOrLeavesTheHeader_IsRejectedBeforeDecoding(
        string damage,
        long version,
        int seconds,
        Type expected
    )
    {
        var (connection, id) = await SeedSixAsync();
        await ExecuteAsync(
            provider,
            connection,
            MoveEventSql(6, 10),
            MoveHeaderSql("updated_at", 10),
            MoveEventSql(version, seconds)
        );
        await using var database = Open(provider, connection);
        var reader = new ObservedDecoder(database);
        var stream = await ObserveAsync(database, id);

        Assert.True(
            expected.IsInstanceOfType(
                await Record.ExceptionAsync(() => reader.ReadBeforeAsync(stream, 6, 3, Token))
            ),
            damage
        );
        Assert.True(
            expected.IsInstanceOfType(
                await Record.ExceptionAsync(() => reader.ReadAfterAsync(stream, 2, 3, Token))
            ),
            damage
        );
        Assert.Equal(0, reader.DecodedCount);
    }

    [Fact]
    public async Task Part_ReachingAnEndThatDiffersFromTheHeader_IsRejectedBeforeDecoding()
    {
        var (connection, id) = await SeedSixAsync();
        await ExecuteAsync(
            provider,
            connection,
            MoveHeaderSql("created_at", -1),
            MoveHeaderSql("updated_at", 1)
        );
        await using var database = Open(provider, connection);
        var reader = new ObservedDecoder(database);
        var stream = await ObserveAsync(database, id);

        // The first event, as part of the result and as the event before it.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadBeforeAsync(stream, 4, 3, Token)
        );
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAfterAsync(stream, 0, 3, Token)
        );
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAfterAsync(stream, 1, 3, Token)
        );
        // The last event.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadBeforeAsync(stream, null, 3, Token)
        );
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAfterAsync(stream, 3, 3, Token)
        );
        Assert.Equal(0, reader.DecodedCount);

        // A part that reaches neither end doesn't compare them.
        Assert.Equal(3, (await reader.ReadAfterAsync(stream, 2, 3, Token)).Count);
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("schema")]
    [InlineData("payload")]
    [InlineData("null")]
    public async Task DecoderFailureOrNullEvent_OnRead_IsThrownWithoutChangingStoredOrTrackedState(
        string damage
    )
    {
        var (connection, id) = await SeedAsync(provider);
        string events = LedgerTable(provider, "events");
        if (damage != "null")
            await ExecuteAsync(
                provider,
                connection,
                damage switch
                {
                    "alias" =>
                        $"UPDATE {events} SET event_name = 'unknown' WHERE stream_version = 2",
                    "schema" => $"UPDATE {events} SET schema_version = 2 WHERE stream_version = 2",
                    _ =>
                        $$"""UPDATE {{events}} SET payload = '{"Amount":"invalid"}' WHERE stream_version = 2""",
                }
            );

        await using var database = Open(provider, connection);
        var reader = new ObservedDecoder(database, returnNull: damage == "null");
        var stream = await ObserveAsync(database, id);

        if (damage == "payload")
            await Assert.ThrowsAsync<JsonException>(() =>
                reader.ReadAsync(stream, cancellationToken: Token)
            );
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reader.ReadAsync(stream, cancellationToken: Token)
            );
        Assert.Equal(2, reader.DecodedCount);
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertCommittedAsync(provider, connection, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledRead_BeforeTheQueryOrDuringDecoding_ThrowsWithoutWriting(
        bool duringDecode
    )
    {
        var (connection, id) = await SeedAsync(provider);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        var stream = await ObserveAsync(database, id);
        commands.Commands.Clear();
        using var cancellation = new CancellationTokenSource();
        var reader = new ObservedDecoder(
            database,
            cancellation: duringDecode ? cancellation : null
        );
        if (!duringDecode)
            cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(stream, cancellationToken: cancellation.Token)
        );
        Assert.Equal(duringDecode ? 1 : 0, reader.DecodedCount);
        Assert.Equal(duringDecode ? 1 : 0, commands.Commands.Count);
        Assert.Empty(database.ChangeTracker.Entries());
        await AssertCommittedAsync(provider, connection, id);
    }

    [Fact]
    public async Task SharedStreamId_AcrossTwoOwners_ReturnsOnlyTheObservedOwnersEvents()
    {
        var (connection, id) = await SeedOwnedAsync();
        foreach (
            var (owner, amounts) in new[]
            {
                ("alpha", new[] { 10, 5, 2 }),
                ("beta", new[] { 100, 30, 40 }),
            }
        )
        {
            var commands = new CommandTrace();
            await using var database = OwnedOpen(connection, owner, commands);
            var stream = await database
                .Set<OwnedStream>()
                .AsNoTracking()
                .SingleAsync(row => row.Id == id, Token);
            commands.Commands.Clear();
            var events = await new OwnedReader(database).ReadAsync(
                stream,
                cancellationToken: Token
            );

            Assert.Equal(amounts, events.Select(item => item.Event.Amount));
            Assert.IsType<Opening>(events[0].Event);
            Assert.All(events.Skip(1), item => Assert.IsType<Adjustment>(item.Event));
            Assert.Empty(database.ChangeTracker.Entries());
            var sql = Assert.Single(commands.Commands);
            Assert.Contains(Generated(database, "Owner") + " =", sql, StringComparison.Ordinal);
            Assert.Contains(Generated(database, "stream_id") + " =", sql, StringComparison.Ordinal);
            Assert.Contains(
                Generated(database, "stream_version") + " <=",
                sql,
                StringComparison.Ordinal
            );
            Assert.Contains("ORDER BY", sql, StringComparison.Ordinal);

            commands.Commands.Clear();
            var last = await new OwnedReader(database).ReadBeforeAsync(stream, null, 2, Token);
            var first = await new OwnedReader(database).ReadAfterAsync(stream, 0, 2, Token);

            Assert.Equal(amounts[1..], last.Select(item => item.Event.Amount));
            Assert.Equal(amounts[..2], first.Select(item => item.Event.Amount));
            Assert.Empty(database.ChangeTracker.Entries());
            Assert.Equal(2, commands.Commands.Count);
            Assert.All(commands.Commands, part =>
            {
                AssertSelectsWithBothBounds(database, part);
                Assert.Contains(
                    Generated(database, "Owner") + " =",
                    part,
                    StringComparison.Ordinal
                );
            });
        }
    }

    [Fact]
    public async Task History_WithAnEventHiddenByAQueryFilter_IsRejected()
    {
        var (connection, id) = await SeedOwnedAsync();
        // A bulk update outside the save path, as the hand-written damage elsewhere is.
        await using (var damage = OwnedOpen(connection, "alpha"))
            await damage
                .Set<OwnedEvent>()
                .IgnoreQueryFilters()
                .Where(row => row.Owner == "alpha" && row.StreamVersion == 2)
                .ExecuteUpdateAsync(row => row.SetProperty(item => item.Visible, false), Token);

        await using var database = OwnedOpen(connection, "alpha");
        var stream = await database
            .Set<OwnedStream>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == id, Token);

        await Assert.ThrowsAsync<EventHistoryException>(() =>
            new OwnedReader(database).ReadAsync(stream, cancellationToken: Token)
        );
        Assert.Empty(database.ChangeTracker.Entries());
        await using var beta = OwnedOpen(connection, "beta");
        var otherStream = await beta.Set<OwnedStream>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == id, Token);
        Assert.Equal(
            170,
            (await new OwnedReader(beta).ReadAsync(otherStream, cancellationToken: Token)).Sum(
                item => item.Event.Amount
            )
        );
    }

    private static void AssertSelectsWithBothBounds(DbContext database, string sql)
    {
        string version = Generated(database, "stream_version");
        Assert.StartsWith("SELECT", sql, StringComparison.Ordinal);
        Assert.Contains(version + " >=", sql, StringComparison.Ordinal);
        Assert.Contains(version + " <=", sql, StringComparison.Ordinal);
    }

    private string MoveEventSql(long version, int seconds) =>
        $"UPDATE {LedgerTable(provider, "events")} SET recorded_at = {provider.AddSecondsSql("recorded_at", seconds)} WHERE stream_version = {version}";

    private string MoveHeaderSql(string column, int seconds) =>
        $"UPDATE {LedgerTable(provider, "event_streams")} SET {column} = {provider.AddSecondsSql(column, seconds)}";

    private async Task<(string Connection, Guid Id)> SeedSixAsync()
    {
        var (connection, id) = await SeedAsync(provider);
        await AppendAsync(connection, id, 4, 3, 2, 1);
        return (connection, id);
    }

    private async Task<(string Connection, Guid Id)> SeedOwnedAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        Guid id = Guid.NewGuid();
        await using var database = OwnedOpen(connection, "alpha");
        await database.Database.EnsureCreatedAsync(Token);
        DateTimeOffset time = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        foreach (
            var (owner, amounts) in new[]
            {
                ("alpha", new[] { 10, 5, 2 }),
                ("beta", new[] { 100, 30, 40 }),
            }
        )
        {
            database.Add(
                new OwnedStream
                {
                    Owner = owner,
                    Id = id,
                    StreamType = "owned",
                    Version = 3,
                    CreatedAt = time,
                    UpdatedAt = time,
                }
            );
            for (int index = 0; index < amounts.Length; index++)
                database.Add(
                    new OwnedEvent
                    {
                        Owner = owner,
                        EventId = Guid.NewGuid(),
                        StreamId = id,
                        StreamVersion = index + 1,
                        EventName = index == 0 ? "opening" : "adjustment",
                        SchemaVersion = 1,
                        RecordedAt = time,
                        Payload =
                            index == 0
                                ? JsonSerializer.SerializeToElement(
                                    new { opening = amounts[index] }
                                )
                                : JsonSerializer.SerializeToElement(new { delta = amounts[index] }),
                    }
                );
        }

        await database.SaveChangesAsync(Token);
        return (connection, id);
    }

    private OwnedDatabase OwnedOpen(string connection, string owner, CommandTrace? commands = null)
    {
        var options = provider.Use(new DbContextOptionsBuilder<OwnedDatabase>(), connection);
        if (commands is not null)
            options.AddInterceptors(commands);

        return new(options.Options, owner, provider);
    }

    private static Task<LedgerStream> ObserveAsync(LedgerDatabase database, Guid id) =>
        database.Set<LedgerStream>().AsNoTracking().SingleAsync(row => row.Id == id, Token);

    private async Task AppendAsync(string connection, Guid id, params int[] amounts)
    {
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        foreach (int amount in amounts)
            aggregate.Move(amount);

        await store.AppendAsync(aggregate, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private interface IOwnedEvent
    {
        int Amount { get; }
    }

    private sealed record Opening(int Amount) : IOwnedEvent;

    private sealed record Adjustment(int Amount) : IOwnedEvent;

    private sealed class OwnedReader(OwnedDatabase database)
        : EventHistoryReader<IOwnedEvent, OwnedStream, OwnedEvent>(database, "owned")
    {
        protected override IOwnedEvent DecodeEvent(OwnedEvent record) =>
            record.EventName switch
            {
                "opening" => new Opening(record.Payload.GetProperty("opening").GetInt32()),
                "adjustment" => new Adjustment(record.Payload.GetProperty("delta").GetInt32()),
                _ => throw new InvalidDataException("Unknown owned event."),
            };
    }

    private sealed class OwnedDatabase(
        DbContextOptions<OwnedDatabase> options,
        string owner,
        TestDatabase provider
    ) : DbContext(options)
    {
        public string Owner { get; } = owner;

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureEventSourcingStorage<OwnedStream, OwnedEvent>(
                stream => new { stream.Owner, stream.Id },
                record => new { record.Owner, record.EventId },
                record => new { record.Owner, record.StreamId },
                new() { Schema = "owned" }
            );
            model.Entity<OwnedStream>().HasQueryFilter(stream => stream.Owner == Owner);
            // Deliberately no event-owner filter: full-key selection must independently isolate owners.
            model.Entity<OwnedEvent>().HasQueryFilter(record => record.Visible);
            provider.MapJson(model.Entity<OwnedEvent>().Property(record => record.Payload));
        }
    }

    private sealed class OwnedStream : IEventStreamRecord
    {
        public string Owner { get; set; } = null!;
        public Guid Id { get; set; }
        public string StreamType { get; set; } = null!;
        public long Version { get; set; }
        public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class OwnedEvent : IStoredEventRecord
    {
        public string Owner { get; set; } = null!;
        public Guid EventId { get; set; }
        public Guid StreamId { get; set; }
        public long StreamVersion { get; set; }
        public string EventName { get; set; } = null!;
        public int SchemaVersion { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public JsonElement Payload { get; set; }
        public bool Visible { get; set; } = true;
    }
}
