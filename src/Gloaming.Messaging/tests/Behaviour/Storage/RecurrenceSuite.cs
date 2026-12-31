using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// What the classes about competing recurrence operations have in common beside the due intents: an
// hourly calendar whose first occurrence is an hour after Due, and single operations.
public abstract class RecurrenceSuite<TStore> : DueIntentSuite<TStore>
{
    private static readonly IntervalRecurrenceCalendar Hourly = new(
        "hourly-v1",
        Due,
        TimeSpan.FromHours(1)
    );

    protected static RecurringIntentKey Generation() => new(Scope, Guid.NewGuid(), Guid.NewGuid());

    protected static Task RegisterAsync(
        RecurrenceHarness<TStore> harness,
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken? token = null
    ) =>
        harness.Recurrence.RegisterAsync(
            transaction,
            key,
            Hourly,
            MissedOccurrences.Skip,
            token ?? Token
        );

    // A generation that is registered and committed.
    protected static async Task<RecurringIntentKey> RegisteredAsync(
        RecurrenceHarness<TStore> harness
    )
    {
        var key = Generation();
        await harness.CommitAsync(transaction => RegisterAsync(harness, transaction, key));
        return key;
    }

    // Planning at Due stages the first occurrence, unless an earlier call did.
    protected static Task<RecurrencePlan> PlanAsync(
        RecurrenceHarness<TStore> harness,
        DbTransaction transaction,
        RecurringIntentKey key,
        CancellationToken? token = null,
        Action? beforeStaging = null
    ) =>
        harness.Recurrence.PlanAsync(
            transaction,
            key,
            Hourly,
            MissedOccurrences.Skip,
            Due,
            10,
            new Envelopes(beforeStaging),
            token ?? Token
        );

    protected static Task<RecurrencePlan> PlanAsync(
        RecurrenceHarness<TStore> harness,
        RecurringIntentKey key
    ) => harness.CommitAsync(transaction => PlanAsync(harness, transaction, key));

    protected static Task<RecurrenceStop> StopAsync(
        RecurrenceHarness<TStore> harness,
        RecurringIntentKey key
    ) =>
        harness.CommitAsync(transaction =>
            harness.Recurrence.StopAsync(transaction, key, 10, Token)
        );

    // Planning calls it after it read the generation and before it writes anything.
    private sealed class Envelopes(Action? beforeStaging) : IRecurrenceEnvelopeFactory
    {
        public OutgoingMessage Create(RecurringOccurrence occurrence)
        {
            beforeStaging?.Invoke();
            return new(occurrence.MessageId, "billing.route", "billing.hourly", 1, Json("{}"));
        }
    }
}
