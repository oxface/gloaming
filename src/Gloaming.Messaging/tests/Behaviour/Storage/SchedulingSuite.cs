namespace Gloaming.Messaging.StorageBehaviour;

// What the shared contribution-set classes have in common beside the due intents: the sets their
// proofs use and single operations in transactions of their own.
public abstract class SchedulingSuite<TStore> : DueIntentSuite<TStore>
{
    // A fresh database with the outbox, due-intent and contribution tables.
    protected abstract Task<SchedulingHarness<TStore>> HarnessAsync();

    protected static ContributionSetKey Set() => new(Scope, Guid.NewGuid(), Guid.NewGuid());

    // Three expected contributors, two required, and a timeout at Due.
    protected static ContributionSetDefinition Definition() =>
        new(
            ["ana", "ben", "cyd"],
            2,
            Message("billing.completed"),
            new(Due, Message("billing.timeout-signal"), Message("billing.timed-out"))
        );

    protected static ContributionValue Value(string payload = """{"value":17}""") =>
        new("billing.answer", 1, Json(payload));

    protected static Task RegisterAsync(
        SchedulingHarness<TStore> harness,
        ContributionSetKey key,
        ContributionSetDefinition definition
    ) =>
        harness.CommitAsync(transaction =>
            harness.ContributionSets().RegisterAsync(transaction, key, definition, Token)
        );

    protected static Task<ContributionResult> AddAsync(
        SchedulingHarness<TStore> harness,
        ContributionSetKey key,
        string contributor,
        ContributionValue? value = null
    ) =>
        harness.CommitAsync(transaction =>
            harness
                .ContributionSets()
                .AddAsync(transaction, key, contributor, value ?? Value(), Token)
        );

    protected static Task<ContributionTimeoutResult> TimeoutAsync(
        SchedulingHarness<TStore> harness,
        ContributionSetKey key,
        DateTimeOffset observedAt
    ) =>
        harness.CommitAsync(transaction =>
            harness.ContributionSets().TimeoutAsync(transaction, key, observedAt, Token)
        );
}
