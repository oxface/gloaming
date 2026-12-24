using Gloaming.Events.Serialization;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;

namespace Gloaming.Samples.Wholesale.Tests.Domain;

// Composes: EventSourcing inline state and Events serialization.
// Protects: the stored stock position is the one its history replays to.
public sealed class StockPositionReplayTests
{
    private static readonly Guid Id = Guid.Parse("e5970000-0000-0000-0000-000000000001");
    private static readonly Guid Item = Guid.Parse("e5970000-0000-0000-0000-000000000002");
    private static readonly Guid Location = Guid.Parse("e5970000-0000-0000-0000-000000000003");
    private static readonly Guid Reservation = Guid.Parse("e5970000-0000-0000-0000-000000000004");

    private static readonly JsonEventCodec<IStockPositionEvent> Codec =
        StockPositionCodec.CreateCodec();
    private static readonly StockPositionStateMapping Mapping = new();

    // The recipe: decide, encode, decode and replay, then compare with the stored state. One
    // decision of each kind, compared after every one.
    [Fact]
    public void StoredState_AfterEachKindOfDecision_EqualsTheReplayOfItsEncodedEvents()
    {
        var position = Open();
        AssertReplaysToTheStoredState(position);

        position.Receive([new(7.50m), new(2.25m, "delivery-1")]);
        AssertReplaysToTheStoredState(position);

        Assert.True(position.TryIssue([new(1.25m), new(0.50m)], out _));
        AssertReplaysToTheStoredState(position);

        Assert.True(position.TryReserve(Reservation, 3m));
        AssertReplaysToTheStoredState(position);

        position.Release(Reservation, 1.5m);
        AssertReplaysToTheStoredState(position);
    }

    // Loading replays one batch, deciding evolves one batch per decision: the size must not matter.
    [Fact]
    public void State_FromTheSameEventsInOneBatchOrOneByOne_IsEqual()
    {
        StockReceipt[] receipts = [new(7.50m, "delivery-1"), new(2.25m, null), new(1m, "last")];
        StockIssue[] issues = [new(1.25m), new(0.50m)];

        var batched = Open();
        batched.Receive(receipts);
        Assert.True(batched.TryIssue(issues, out _));

        var single = Open();
        foreach (var receipt in receipts)
            single.Receive([receipt]);

        foreach (var issue in issues)
            Assert.True(single.TryIssue([issue], out _));

        Assert.Equal(batched.PendingEvents, single.PendingEvents);
        Assert.Equal(batched.State, single.State);
        Assert.Equal(Replay(batched).State, single.State);
    }

    private static StockPositionAggregate Open() =>
        StockPositionAggregate.Create(new OpenStockPosition(Id, Item, Location, "EA", 0));

    private static void AssertReplaysToTheStoredState(StockPositionAggregate position)
    {
        var row = Mapping.ToRow(position);
        // The store fills the key and the version.
        row.StreamId = position.Id;
        row.Version = position.Version;

        var stored = Mapping.ToAggregate(row);
        var replayed = Replay(position);

        Assert.Equal(replayed.Version, stored.Version);
        Assert.Equal(replayed.State, stored.State);
    }

    private static StockPositionAggregate Replay(StockPositionAggregate position) =>
        StockPositionAggregate.FromHistory(
            position.Id,
            position.Version,
            position.PendingEvents.Select(@event =>
            {
                var encoded = Codec.Serialize(@event);
                return Codec.Deserialize(encoded.EventName, encoded.SchemaVersion, encoded.Payload);
            })
        );
}
