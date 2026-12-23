using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

namespace Gloaming.Messaging.StorageBehaviour;

public abstract partial class SchedulingBehaviour<TStore>
{
    // Planning writes the generation's progress with the occurrences, so the caller's commit alone
    // keeps both and the next plan continues from them.
    [Fact]
    public async Task Recurrence_PlannedAndCommittedTwice_StagesEachOccurrenceOnce()
    {
        await using var harness = await HarnessAsync();
        var key = new RecurringIntentKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        var definition = RecurrenceDefinition.Every(
            "hourly-v1",
            Due,
            TimeSpan.FromHours(1),
            MissedOccurrences.CatchUp(10)
        );
        await harness.CommitAsync(transaction =>
            harness.RegisterGenerationAsync(transaction, key, definition)
        );

        Assert.Equal(new(3, 2, false), await PlanAsync());
        Assert.Equal(new(0, 0, false), await PlanAsync());
        Assert.Equal(3L, await IntentsAsync(harness, DueIntentState.Pending));

        Task<RecurrencePlan> PlanAsync() =>
            harness.CommitAsync(transaction =>
                harness.PlanGenerationAsync(
                    transaction,
                    key,
                    definition,
                    Due.AddHours(2),
                    occurrence =>
                        new(occurrence.MessageId, "billing.route", "billing.hourly", 1, Json("{}"))
                )
            );
    }
}
