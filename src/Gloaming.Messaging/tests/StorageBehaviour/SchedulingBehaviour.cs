using System.Data.Common;
using System.Text.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// The due-intent and contribution-set behaviours every storage path keeps. A suite derives this
// class once and supplies the harness. Every fact holds on every database; what needs two
// concurrent writers is in CompetingSchedulingBehaviour.
public abstract partial class SchedulingBehaviour<TStore>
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
    private static JsonElement Sized(int bytes) => Json($"\"{new string('x', bytes - 2)}\"");

    // Every envelope field, with a payload at the deepest nesting admission allows.
    private static OutgoingMessage Complete() =>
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
        int maximum = 100,
        string scope = Scope
    ) =>
        harness.CommitAsync(transaction =>
            harness.DueIntents().ReleaseAsync(transaction, scope, cutoff, maximum, Token)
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
        while (await dispatcher.DispatchNextAsync(connection, Token) != OutboxDispatchResult.NoWork)
            continue;

        return publisher.Messages;
    }

    private static void AssertSameEnvelope(OutgoingMessage expected, OutgoingMessage actual)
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
    private static async Task<TException> RefusedAsync<TException>(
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
