using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.StorageBehaviour;

// What the shared due-intent and contribution-set classes have in common: the occurrences, sets and
// envelopes their proofs use, single operations in transactions of their own, and reads of the
// stored rows.
public abstract class SchedulingSuite<TStore>
{
    protected const string Scope = "billing";
    protected static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    // A fresh database with the outbox, due-intent and contribution tables.
    protected abstract Task<SchedulingHarness<TStore>> HarnessAsync();

    protected static DueIntentKey Occurrence(string scope = Scope, Guid? schedule = null) =>
        new(scope, schedule ?? Guid.NewGuid(), Guid.NewGuid());

    protected static OutgoingMessage Message(string name = "billing.reminder") =>
        new(Guid.NewGuid(), "billing.route", name, 1, Json("""{"amount":7}"""), "tenant-alpha");

    protected static JsonElement Json(string text) => JsonElement.Parse(text);

    // A JSON string value whose text has exactly this many bytes.
    protected static JsonElement Sized(int bytes) => Json($"\"{new string('x', bytes - 2)}\"");

    // Every envelope field, with a payload at the deepest nesting admission allows.
    protected static OutgoingMessage Complete() =>
        new(
            Guid.NewGuid(),
            "selected-route",
            "selected.wire-name",
            3,
            Json(new string('[', 64) + "\"résumé\"" + new string(']', 64)),
            "tenant-beta",
            "selected-conversation",
            "selected-cause",
            "00-11111111111111111111111111111111-2222222222222222-01",
            "vendor=value"
        );

    protected static async Task<OutgoingMessage> StageAsync(
        SchedulingHarness<TStore> harness,
        DueIntentKey key,
        DateTimeOffset dueAt
    )
    {
        var message = Message();
        await harness.CommitAsync(transaction =>
            harness.DueIntents().StageAsync(transaction, key, dueAt, message, Token)
        );
        return message;
    }

    protected static Task<IReadOnlyList<Guid>> ReleaseAsync(
        SchedulingHarness<TStore> harness,
        DateTimeOffset cutoff,
        int maxCount = 100,
        string scope = Scope
    ) =>
        harness.CommitAsync(transaction =>
            harness.DueIntents().ReleaseAsync(transaction, scope, cutoff, maxCount, Token)
        );

    protected static Task<DueIntentSuppression> SuppressAsync(
        SchedulingHarness<TStore> harness,
        DueIntentKey key
    ) =>
        harness.CommitAsync(transaction =>
            harness.DueIntents().SuppressAsync(transaction, key, Token)
        );

    protected static Task<long> IntentsAsync(
        SchedulingHarness<TStore> harness,
        DueIntentState state
    ) => harness.CountAsync(harness.DueIntentTable, $"state = {(int)state}");

    protected static Task<long> OutboxAsync(SchedulingHarness<TStore> harness) =>
        harness.CountAsync(harness.Storage.OutboxTable);

    // Dispatches everything the outbox holds, in its order.
    protected static async Task<List<OutgoingMessage>> DispatchAsync(
        SchedulingHarness<TStore> harness
    )
    {
        var publisher = new CapturingPublisher();
        var dispatcher = harness.Storage.Dispatcher(publisher);
        var connection = await harness.Storage.DispatchConnectionAsync();
        while (
            await dispatcher.DispatchAsync(connection, 1, Token)
            != new OutboxDispatchResult(0, 0, 0)
        )
            continue;

        return publisher.Messages;
    }

    protected static void AssertSameEnvelope(OutgoingMessage expected, OutgoingMessage actual)
    {
        Assert.Equal(expected.MessageId, actual.MessageId);
        Assert.Equal(expected.RouteKey, actual.RouteKey);
        Assert.Equal(expected.MessageName, actual.MessageName);
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion);
        Assert.Equal(expected.TenantKey, actual.TenantKey);
        Assert.Equal(expected.CorrelationId, actual.CorrelationId);
        Assert.Equal(expected.CausationId, actual.CausationId);
        Assert.Equal(expected.TraceParent, actual.TraceParent);
        Assert.Equal(expected.TraceState, actual.TraceState);
        Assert.True(JsonElement.DeepEquals(expected.Payload, actual.Payload));
    }

    // Asserts the call is refused and the transaction it was given still works and holds nothing.
    protected static async Task<TException> RefusedAsync<TException>(
        SchedulingHarness<TStore> harness,
        Func<DbTransaction, Task> call
    )
        where TException : Exception
    {
        await using var transaction = await harness.Storage.BeginAsync();
        var refused = await Assert.ThrowsAsync<TException>(() => call(transaction.Transaction));
        await transaction.CommitAsync();
        return refused;
    }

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

    private sealed class CapturingPublisher : IMessagePublisher
    {
        public List<OutgoingMessage> Messages { get; } = [];

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }
}
