using System.Text.Json;

namespace Gloaming.Messaging.Tests;

public sealed class BacklogContractTests
{
    [Fact]
    public void BacklogSnapshot_WhenSerialized_CarriesOnlyCountsObservationTimeAndAge()
    {
        var snapshot = new OutboxBacklogSnapshot(
            DateTimeOffset.UnixEpoch,
            5,
            2,
            1,
            2,
            1,
            TimeSpan.FromMinutes(10)
        );

        using var json = JsonSerializer.SerializeToDocument(snapshot);

        Assert.Equal(
            [
                "DeadLetters",
                "Delayed",
                "Eligible",
                "Leased",
                "ObservedAt",
                "OldestEligibleAge",
                "Pending",
            ],
            json.RootElement.EnumerateObject().Select(property => property.Name).Order()
        );
    }

    [Fact]
    public void OldestEligibleAge_OfARowQueuedAfterTheObservation_IsZero()
    {
        var snapshot = new OutboxBacklogSnapshot(
            DateTimeOffset.UnixEpoch,
            1,
            1,
            0,
            0,
            0,
            TimeSpan.FromSeconds(-1)
        );

        Assert.Equal(TimeSpan.Zero, snapshot.OldestEligibleAge);
        var copy = snapshot with { OldestEligibleAge = TimeSpan.FromSeconds(-2) };
        Assert.Equal(TimeSpan.Zero, copy.OldestEligibleAge);
    }

    [Fact]
    public void OldestWaitingAge_OfADeliveryReceivedAfterTheObservation_IsZero()
    {
        var backlog = new InboxSubscriptionBacklog("billing", 1, 1, 0, TimeSpan.FromSeconds(-1));

        Assert.Equal(TimeSpan.Zero, backlog.OldestWaitingAge);
        var copy = backlog with { OldestWaitingAge = TimeSpan.FromSeconds(-2) };
        Assert.Equal(TimeSpan.Zero, copy.OldestWaitingAge);
    }
}
