namespace Gloaming.Messaging.StorageBehaviour;

public abstract partial class SchedulingBehaviour<TStore>
{
    [Fact]
    public async Task ContributionConflict_InOneOfTwoSets_NamesTheSetAndTheContributor()
    {
        await using var harness = await HarnessAsync();
        var key = Set();
        await RegisterAsync(harness, Set(), Definition());
        await RegisterAsync(harness, key, Definition());
        await AddAsync(harness, key, "ana", Value("""{"a":1}"""));

        var conflict = await RefusedAsync<ContributionConflictException>(harness, transaction =>
            harness
                .ContributionSets()
                .AddAsync(transaction, key, "ana", Value("""{"a":2}"""), Token)
        );

        Assert.Equal((key, "ana"), (conflict.Key, conflict.ContributorId));
    }
}
