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
}
