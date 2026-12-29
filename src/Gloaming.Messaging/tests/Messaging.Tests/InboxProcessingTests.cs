using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// The shipped sequence of a processing step of several deliveries, over storage steps without a
// database: its savepoints, its telemetry, and what a throwing listener changes. What a step stores
// is in each database's suite.
[Collection(typeof(AttemptsOutsideInstrumentationTests))]
public sealed class InboxProcessingTests
{
    private const string BatchSpan = "gloaming.messaging.inbox.process_batch";
    private const string DeliverySpan = "gloaming.messaging.inbox.process";

    private static readonly string[] Three = ["a", "b", "c"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Savepoints of earlier deliveries can still exist, so with one name for all, a later delivery
    // could roll back to the savepoint of an earlier one, and undo what others did since.
    [Fact]
    public async Task ProcessingStep_OfSeveralDeliveries_GivesEachASavepointOfItsOwn()
    {
        var storage = new Storage("a", "refused", "unreadable", "b");

        Assert.Equal(new InboxProcessingResult(2, 2), await storage.ProcessAsync(Token));

        string[] saved =
        [
            .. storage.Steps.Where(step => step.StartsWith("save", StringComparison.Ordinal)),
        ];
        Assert.Equal(3, saved.Distinct().Count());
        string[] savepoints = [.. saved.Select(step => step["save ".Length..])];
        Assert.Equal(
            [
                "lock 10",
                $"save {savepoints[0]}",
                "handle a",
                "complete a",
                $"release {savepoints[0]}",
                $"save {savepoints[1]}",
                "handle refused",
                $"rollback {savepoints[1]}",
                "fail refused: processing-failed",
                "fail unreadable: materialization-failed",
                $"save {savepoints[2]}",
                "handle b",
                "complete b",
                $"release {savepoints[2]}",
            ],
            storage.Steps
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(MessagingStorageRules.MaxProcessingBatchSize + 1)]
    public async Task ProcessingStep_OfASizeOutsideTheLimits_LocksNothing(int batchSize)
    {
        var storage = new Storage("a");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            storage.ProcessAsync(Token, batchSize)
        );

        Assert.Empty(storage.Steps);
    }

    // Each delivery has the span, the metrics and the log entry of a step for one, under the
    // batch's span.
    [Fact]
    public async Task BatchTelemetry_ForMixedOutcomes_HasOneSpanForTheBatchAndOneForEachDelivery()
    {
        using var probe = new MessagingTelemetryProbe();
        using var caller = new Activity("caller").Start();
        var storage = new Storage("a", "refused", "b");
        var current = new List<ActivitySpanId>();
        storage.OnHandle = _ => current.Add(Activity.Current!.SpanId);

        await storage.ProcessAsync(Token);

        Assert.Same(caller, Activity.Current);
        var batch = Assert.Single(probe.Spans, span => span.OperationName == BatchSpan);
        Assert.Equal(caller.SpanId, batch.ParentSpanId);
        Assert.Equal(ActivityKind.Internal, batch.Kind);
        Assert.Equal(3, batch.GetTagItem("messaging.batch.message_count"));
        Assert.Equal("process", batch.GetTagItem("messaging.operation.name"));
        Assert.Equal(ActivityStatusCode.Unset, batch.Status);
        Assert.Equal([("process", 3)], probe.BatchSizes);
        var deliveries = probe.Spans.Where(span => span != batch).ToArray();
        Assert.All(deliveries, span => Assert.Equal(DeliverySpan, span.OperationName));
        Assert.All(deliveries, span => Assert.Equal(batch.SpanId, span.ParentSpanId));
        Assert.Equal(current, deliveries.Select(span => span.SpanId));
        Assert.Equal(
            ["processed", "failed", "processed"],
            deliveries.Select(span => span.GetTagItem("gloaming.messaging.result"))
        );
        Assert.Equal(
            3,
            probe.Metrics.Count(metric => metric.Instrument == "gloaming.messaging.attempts")
        );
        var entry = Assert.Single(storage.Logger.Entries);
        Assert.Equal(storage.Id("refused"), entry.MessageId);
        Assert.IsType<IOException>(entry.Exception);
    }

    // The size asked for decides, not the number found: a worker with a larger size measures its
    // batches of one too.
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task BatchTelemetry_ForOneDelivery_ExistsOnlyForASizeAboveOne(
        int batchSize,
        bool exists
    )
    {
        using var probe = new MessagingTelemetryProbe();

        Assert.Equal(
            new InboxProcessingResult(1, 0),
            await new Storage("a").ProcessAsync(Token, batchSize)
        );

        Assert.Single(probe.Spans, span => span.OperationName == DeliverySpan);
        Assert.Equal(exists ? 1 : 0, probe.Spans.Count(span => span.OperationName == BatchSpan));
        Assert.Equal(exists ? [("process", 1)] : [], probe.BatchSizes);
    }

    [Fact]
    public async Task BatchTelemetry_ForAnEmptyQueue_IsAbsent()
    {
        using var probe = new MessagingTelemetryProbe();

        Assert.Equal(new InboxProcessingResult(0, 0), await new Storage().ProcessAsync(Token));

        Assert.Empty(probe.Spans);
        Assert.Empty(probe.BatchSizes);
    }

    // The driver's spans become children of the current one. The lock belongs to the caller, and
    // what is written for a delivery to the span of that delivery, whatever the size.
    [Theory]
    [InlineData(1, "caller")]
    [InlineData(10, BatchSpan)]
    public async Task CurrentSpan_OfEachStatement_IsThatOfItsDeliveryFromTheHandlerOn(
        int batchSize,
        string aroundTheAttempts
    )
    {
        using var probe = new MessagingTelemetryProbe();
        using var caller = new Activity("caller").Start();
        foreach (string name in new[] { "a", "refused" })
        {
            var storage = new Storage(name);

            await storage.ProcessAsync(Token, batchSize);

            Assert.Equal(
                [
                    "caller",
                    aroundTheAttempts,
                    .. Enumerable.Repeat(DeliverySpan, storage.Steps.Count - 2),
                ],
                storage.SpanNames
            );
            Assert.StartsWith("lock", storage.Steps[0], StringComparison.Ordinal);
            Assert.StartsWith("save", storage.Steps[1], StringComparison.Ordinal);
        }
    }

    // The step throws what its caller logs, and marks its span. A cancellation is no error.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchSpan_OfABatchThatThrows_HasAnErrorUnlessTheCallerCancelled(
        bool cancelled
    )
    {
        using var probe = new MessagingTelemetryProbe();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage("a", "refused") { Unrecorded = new IOException("storage") };
        storage.OnHandle = name =>
        {
            if (!cancelled || name != "refused")
                return;

            caller.Cancel();
            caller.Token.ThrowIfCancellationRequested();
        };

        var thrown = await Record.ExceptionAsync(() => storage.ProcessAsync(caller.Token));

        Assert.IsType(
            cancelled
                ? typeof(OperationCanceledException)
                : typeof(InboxFailureAccountingException),
            thrown
        );
        var batch = Assert.Single(probe.Spans, span => span.OperationName == BatchSpan);
        Assert.Equal(cancelled ? ActivityStatusCode.Unset : ActivityStatusCode.Error, batch.Status);
        Assert.Equal(
            cancelled ? null : typeof(InboxFailureAccountingException).FullName,
            batch.GetTagItem("error.type")
        );
        Assert.Empty(storage.Logger.Entries);
    }

    // The listener keeps one delivery from its handler. The others go on, so the caller commits,
    // and the fault is in the log.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProcessingStep_WhoseListenerThrowsBeforeOneHandler_ProcessesTheOthersAndLogsTheFault(
        int position
    )
    {
        var fault = new InvalidOperationException("listener");
        var storage = new Storage(Three);
        using var listener = Throwing(fault, span => IsOf(span, storage.Id(Three[position])));

        Assert.Equal(new InboxProcessingResult(2, 0), await storage.ProcessAsync(Token));

        Assert.Equal(Three.Where((_, index) => index != position), storage.Handled);
        Assert.Equal(
            (LogLevel.Error, storage.Id(Three[position]), fault),
            Assert.Single(storage.Logger.Entries)
        );
    }

    // Without an outcome there is nothing to commit. The caller gets the first fault, as from a
    // step for one delivery, and the log the others.
    [Fact]
    public async Task ProcessingStep_WhoseListenerThrowsBeforeEveryHandler_ThrowsTheFirstFault()
    {
        var storage = new Storage("a", "b");
        var faultOfA = new InvalidOperationException("a");
        var faultOfB = new InvalidOperationException("b");
        using var first = Throwing(faultOfA, span => IsOf(span, storage.Id("a")));
        using var second = Throwing(faultOfB, span => IsOf(span, storage.Id("b")));

        Assert.Same(
            faultOfA,
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ProcessAsync(Token))
        );

        Assert.Empty(storage.Handled);
        Assert.Equal(
            (LogLevel.Error, storage.Id("b"), faultOfB),
            Assert.Single(storage.Logger.Entries)
        );
    }

    // A step that throws for another reason still reports the fault that kept a delivery from its
    // handler.
    [Fact]
    public async Task ProcessingStep_ThatThrowsAfterAListenerFault_LogsTheFault()
    {
        var fault = new InvalidOperationException("listener");
        var storage = new Storage("a", "refused") { Unrecorded = new IOException("storage") };
        using var listener = Throwing(fault, span => IsOf(span, storage.Id("a")));

        await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            storage.ProcessAsync(Token)
        );

        Assert.Equal(
            (LogLevel.Error, storage.Id("a"), fault),
            Assert.Single(storage.Logger.Entries)
        );
    }

    [Fact]
    public async Task BatchSpan_WhoseListenerThrowsAtItsStart_PreventsEveryHandler()
    {
        var fault = new InvalidOperationException("listener");
        var storage = new Storage("a", "b");
        using var listener = Throwing(fault, span => span.OperationName == BatchSpan);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ProcessAsync(Token))
        );

        Assert.Equal(["lock 10"], storage.Steps);
        Assert.Empty(storage.Logger.Entries);
    }

    // .NET leaves a span current when a listener throws at its stop.
    [Fact]
    public async Task BatchSpan_WhoseListenerThrowsAtItsStop_LeavesTheResultAndLogsUnderTheCaller()
    {
        using var caller = new Activity("caller").Start();
        var fault = new InvalidOperationException("listener");
        var storage = new Storage("a", "b");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = span =>
            {
                if (span.OperationName == BatchSpan)
                    throw fault;
            },
        };
        ActivitySource.AddActivityListener(listener);

        Assert.Equal(new InboxProcessingResult(2, 0), await storage.ProcessAsync(Token));

        Assert.Equal((LogLevel.Error, null, fault), Assert.Single(storage.Logger.Entries));
        Assert.Same(caller, Assert.Single(storage.Logger.Activities));
    }

    private static bool IsOf(Activity span, Guid messageId) =>
        messageId.ToString().Equals(span.GetTagItem("messaging.message.id"));

    private static ActivityListener Throwing(Exception fault, Predicate<Activity> atTheStartOf)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref _) => ActivitySamplingResult.AllData,
            ActivityStarted = span =>
            {
                if (atTheStartOf(span))
                    throw fault;
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class Store;

    // The deliveries of one queue by name. The handler refuses "refused", and "unreadable" forms no
    // envelope. Lists each step in order.
    private sealed class Storage(params string[] names) : IInboxHandler<Store>
    {
        private readonly Dictionary<string, Guid> _ids = names.ToDictionary(
            name => name,
            _ => Guid.NewGuid()
        );

        public List<string> Steps { get; } = [];

        // The name of the span that was current at each step.
        public List<string?> SpanNames { get; } = [];

        public void Add(string step)
        {
            Steps.Add(step);
            SpanNames.Add(Activity.Current?.OperationName);
        }

        public IEnumerable<string> Handled =>
            Steps
                .Where(step => step.StartsWith("handle ", StringComparison.Ordinal))
                .Select(step => step["handle ".Length..]);

        public Action<string>? OnHandle { get; set; }

        // What the recording of a failure throws.
        public Exception? Unrecorded { get; init; }

        public RecordingLogger Logger { get; } = new();

        public Guid Id(string name) => _ids[name];

        public string Name(Guid id) => _ids.Single(pair => pair.Value == id).Key;

        public Task<InboxProcessingResult> ProcessAsync(
            CancellationToken caller,
            int batchSize = 10
        ) =>
            new Processor(this).ProcessAsync(
                new Transaction(this),
                "orders",
                this,
                batchSize,
                caller
            );

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            string name = Name(delivery.Message.MessageId);
            Add("handle " + name);
            OnHandle?.Invoke(name);
            return name == "refused"
                ? Task.FromException(new IOException(name))
                : Task.CompletedTask;
        }

        public IReadOnlyList<RetainedIncoming> Lock(int batchSize)
        {
            Add($"lock {batchSize}");
            return
            [
                .. names.Select(name => new RetainedIncoming(
                    "billing",
                    Id(name),
                    0,
                    0,
                    "placed",
                    1,
                    name == "unreadable" ? "{" : "{}",
                    null,
                    null,
                    null,
                    null,
                    null
                )),
            ];
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, Guid? MessageId, Exception? Exception)> Entries { get; } = [];

        // The current activity of each entry.
        public List<Activity?> Activities { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            Entries.Add(
                (
                    logLevel,
                    (Guid?)values.FirstOrDefault(pair => pair.Key == "MessageId").Value,
                    exception
                )
            );
            Activities.Add(Activity.Current);
        }
    }

    private sealed class Processor(Storage storage)
        : InboxProcessor<Store>(TimeSpan.Zero, null, storage.Logger)
    {
        protected override void RequireLocking(DbTransaction transaction) { }

        protected override Task<IReadOnlyList<RetainedIncoming>> LockAsync(
            DbTransaction transaction,
            string subscriptionKey,
            int batchSize,
            CancellationToken cancellationToken
        ) => Task.FromResult(storage.Lock(batchSize));

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery
        )
        {
            storage.Add("complete " + storage.Name(delivery.MessageId));
            return Task.FromResult(true);
        }

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery,
            AccountedFailure failure
        )
        {
            storage.Add($"fail {storage.Name(delivery.MessageId)}: {failure.Code}");
            return storage.Unrecorded is null
                ? Task.FromResult(true)
                : Task.FromException<bool>(storage.Unrecorded);
        }
    }

    private sealed class Transaction(Storage storage) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new UnusedConnection();

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();

        public override void Save(string savepointName) => storage.Add("save " + savepointName);

        public override void Rollback(string savepointName) =>
            storage.Add("rollback " + savepointName);

        public override void Release(string savepointName) =>
            storage.Add("release " + savepointName);
    }
}
