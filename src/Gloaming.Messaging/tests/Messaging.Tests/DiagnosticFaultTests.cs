using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// What a dispatch and an inbox step record and report for one message when the host's logger or a
// telemetry listener throws. "inbox batch" is a step with a larger size, which has the batch's span
// around the attempt. OutboxDispatchTests and InboxProcessingTests have the same for several
// messages. Both are the shipped sequences over storage steps without a database. A diagnostic
// throws before the span exists, in the sampler ("start"), once the span has "started", as it
// becomes the "current" activity, at its "stop", on the count of the attempt ("metrics"), on its
// "duration" or in the "log".
[Collection(typeof(AttemptsOutsideInstrumentationTests))]
public sealed class DiagnosticFaultTests
{
    private static readonly Guid MessageId = Guid.NewGuid();

    public static MatrixTheoryData<string, string, string> StartFaults =>
        new(
            ["outbox", "inbox", "inbox batch"],
            ["accepted", "unreadable"],
            ["start", "started", "current"]
        );

    public static TheoryData<string, string, string> InboxFaults
    {
        get
        {
            var faults = new TheoryData<string, string, string>();
            foreach (string role in new[] { "inbox", "inbox batch" })
            {
                faults.Add(role, "accepted", "stop");
                faults.Add(role, "accepted", "metrics");
                faults.Add(role, "refused", "log");
                faults.Add(role, "unreadable", "start");
                faults.Add(role, "unreadable", "log");
            }

            return faults;
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("outbox", "accepted", "stop")]
    [InlineData("outbox", "accepted", "metrics")]
    [InlineData("outbox", "refused", "stop")]
    [InlineData("outbox", "refused", "metrics")]
    [InlineData("outbox", "unreadable", "start")]
    [InlineData("outbox", "unreadable", "stop")]
    [InlineData("inbox", "refused", "stop")]
    [InlineData("inbox batch", "refused", "stop")]
    [InlineData("inbox", "refused", "metrics")]
    [InlineData("inbox batch", "refused", "metrics")]
    [InlineData("inbox", "unreadable", "start")]
    [InlineData("inbox batch", "unreadable", "start")]
    [InlineData("inbox", "unreadable", "stop")]
    [InlineData("inbox batch", "unreadable", "stop")]
    public async Task UnconfirmedOutcome_BesideADiagnosticFault_IsReportedWithItsMessageAndCause(
        string role,
        string message,
        string diagnostic
    )
    {
        var storage = new Storage(role, message) { Unconfirmed = new IOException("storage") };
        using var throwing = storage.Throw(diagnostic, new InvalidOperationException(diagnostic));

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => storage.AttemptAsync(Token));

        (Guid, Exception?) reported = thrown switch
        {
            OutboxOutcomeNotConfirmedException { CompletionFailures: [var completion] } => (
                completion.MessageId,
                completion.InnerException
            ),
            OutboxOutcomeNotConfirmedException { AccountingFailures: [var accounting] } => (
                accounting.MessageId,
                accounting.AccountingFailure
            ),
            InboxFailureAccountingException step => (step.MessageId, step.AccountingFailure),
            _ => (Guid.Empty, thrown),
        };
        Assert.Equal((MessageId, storage.Unconfirmed), reported);
    }

    // The span and the metrics of the attempt end too, and name the outcome and not the fault.
    [Theory]
    [InlineData("accepted", "stop", "published", null)]
    [InlineData("accepted", "metrics", "published", null)]
    [InlineData("accepted", "duration", "published", null)]
    [InlineData("refused", "log", "failed", "System.IO.IOException")]
    public async Task DispatchOutcome_BesideADiagnosticFault_IsRecordedBeforeTheFaultIsThrown(
        string message,
        string diagnostic,
        string result,
        string? errorType
    )
    {
        // Listeners are called in the order in which they were added, so the probe comes first.
        using var probe = new MessagingTelemetryProbe();
        var fault = new InvalidOperationException(diagnostic);
        var storage = new Storage("outbox", message);
        using var throwing = storage.Throw(diagnostic, fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.AttemptAsync(Token))
        );

        Assert.Equal(storage.StepsOfTheOutcome, storage.Steps);
        var span = Assert.Single(probe.Spans);
        Assert.Equal(result, span.GetTagItem("gloaming.messaging.result"));
        Assert.Equal(errorType, span.GetTagItem("error.type"));
        Assert.Equal([result, result], probe.Metrics.Select(metric => metric.Result));
    }

    // The caller commits what an inbox step records, and a throw would make it roll back instead.
    [Theory]
    [MemberData(nameof(InboxFaults))]
    public async Task InboxStep_BesideADiagnosticFault_ReturnsItsOutcomeAndLogsTheFault(
        string role,
        string message,
        string diagnostic
    )
    {
        var fault = new InvalidOperationException(diagnostic);
        var storage = new Storage(role, message);
        using var throwing = storage.Throw(diagnostic, fault);

        Assert.Equal(
            message == "accepted"
                ? new InboxProcessingResult(1, 0)
                : new InboxProcessingResult(0, 1),
            await storage.AttemptAsync(Token)
        );

        Assert.Equal(storage.StepsOfTheOutcome, storage.Steps);
        Assert.Contains((LogLevel.Error, MessageId, fault), storage.Logger.Entries);
    }

    // The logger here throws on every entry, those about the faults included. It still gets each
    // exception once: the handler's, its own and the listener's.
    [Fact]
    public async Task InboxStep_WhoseLoggerAlwaysThrows_ReturnsItsOutcomeAndOffersEachException()
    {
        var logging = new InvalidOperationException("logger");
        var listening = new InvalidOperationException("listener");
        var storage = new Storage("inbox", "refused");
        storage.Throw("log", logging);
        using var throwing = storage.Throw("stop", listening);

        Assert.Equal(new InboxProcessingResult(0, 1), await storage.AttemptAsync(Token));

        Assert.Equal(storage.StepsOfTheOutcome, storage.Steps);
        var offered = storage.Logger.Entries.Select(entry => entry.Exception).ToArray();
        Assert.IsType<IOException>(offered[0]);
        Assert.Equal([logging, listening], offered.Skip(1));
    }

    // The failure of an unreadable row is known before its attempt starts.
    [Fact]
    public async Task UnreadableRow_WhoseDispatchFaultsAtItsStart_IsDeadLetteredBeforeTheFaultIsThrown()
    {
        var fault = new InvalidOperationException("sampler");
        var storage = new Storage("outbox", "unreadable");
        using var throwing = storage.Throw("start", fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.AttemptAsync(Token))
        );

        Assert.Equal(storage.StepsOfTheOutcome, storage.Steps);
    }

    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("inbox batch")]
    public async Task Message_WhoseAttemptFaultsAtItsStart_IsNeitherOfferedNorRecorded(string role)
    {
        var fault = new InvalidOperationException("sampler");
        var storage = new Storage(role, "accepted");
        using var throwing = storage.Throw("start", fault);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.AttemptAsync(Token))
        );

        Assert.Empty(storage.Steps);
    }

    // An attempt that starts ends too, whatever throws at its start. It has failed: with the fault,
    // which kept the message from the publisher or handler, or with the error of an unreadable row,
    // whose failure is recorded all the same.
    [Theory]
    [MemberData(nameof(StartFaults))]
    public async Task Attempt_WhoseStartFaults_EndsItsSpanAndIsCountedOnce(
        string role,
        string message,
        string diagnostic
    )
    {
        using var probe = new MessagingTelemetryProbe();
        var fault = new InvalidOperationException(diagnostic);
        var storage = new Storage(role, message);
        using var throwing = storage.Throw(diagnostic, fault);

        var thrown = await Record.ExceptionAsync(() => storage.AttemptAsync(Token));

        bool unreadable = message == "unreadable";
        Assert.Same(
            role.StartsWith("inbox", StringComparison.Ordinal) && unreadable ? null : fault,
            thrown
        );
        Assert.Equal(unreadable ? storage.StepsOfTheOutcome : [], storage.Steps);
        // The entry about an unreadable row carries no exception; one about a fault does.
        Assert.Equal(
            unreadable,
            storage.Logger.Entries.Contains((LogLevel.Error, MessageId, null))
        );
        // A fault is logged only by the operation that doesn't throw it.
        Assert.Equal(
            thrown is null,
            storage.Logger.Entries.Contains((LogLevel.Error, MessageId, fault))
        );
        Assert.Equal(["failed", "failed"], probe.Metrics.Select(metric => metric.Result));
        // Only a step that asks for more than one has a span of its own beside that of the message.
        var spans = probe
            .Spans.Where(span => role != "inbox batch" || Storage.IsOfTheMessage(span))
            .ToArray();
        // Without a sampling decision there is no span.
        if (diagnostic == "start")
        {
            Assert.Empty(spans);
            return;
        }

        var span = Assert.Single(spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("failed", span.GetTagItem("gloaming.messaging.result"));
        Assert.Equal(
            unreadable ? "System.Text.Json.JsonReaderException" : fault.GetType().FullName,
            span.GetTagItem("error.type")
        );
    }

    // The caller's cancellation is no failed attempt, also when a listener throws it at the start.
    [Theory]
    [InlineData(true, "cancelled", ActivityStatusCode.Unset)]
    [InlineData(false, "failed", ActivityStatusCode.Error)]
    public async Task Dispatch_WhoseListenerThrowsACancellationAtTheStart_IsCancelledOnlyByTheCaller(
        bool callerCancels,
        string result,
        ActivityStatusCode status
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var probe = new MessagingTelemetryProbe();
        var fault = new OperationCanceledException("listener");
        var storage = new Storage("outbox", "accepted");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStarted = _ =>
            {
                if (callerCancels)
                    caller.Cancel();

                throw fault;
            },
        };
        ActivitySource.AddActivityListener(listener);

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                storage.AttemptAsync(caller.Token)
            )
        );

        Assert.Empty(storage.Steps);
        var span = Assert.Single(probe.Spans);
        Assert.Equal((result, status), (span.GetTagItem("gloaming.messaging.result"), span.Status));
        Assert.Equal([result, result], probe.Metrics.Select(metric => metric.Result));
    }

    // .NET leaves a span current when a listener throws at its stop.
    [Fact]
    public async Task InboxStep_WhoseListenerThrowsAtTheStop_LogsTheFaultUnderTheCallersActivity()
    {
        using var caller = new Activity("caller").Start();
        var storage = new Storage("inbox", "accepted");
        using var throwing = storage.Throw("stop", new InvalidOperationException("listener"));

        await storage.AttemptAsync(Token);

        Assert.Same(caller, Assert.Single(storage.Logger.Activities));
    }

    [Theory]
    [InlineData("unreadable", "start", "log")]
    [InlineData("unreadable", "started", "log")]
    [InlineData("accepted", "started", "stop")]
    [InlineData("unreadable", "log", "stop")]
    [InlineData("refused", "log", "stop")]
    [InlineData("accepted", "metrics", "stop")]
    public async Task Dispatch_WithTwoDiagnosticFaults_ThrowsTheFirst(
        string message,
        string first,
        string second
    )
    {
        var fault = new InvalidOperationException(first);
        var storage = new Storage("outbox", message);
        using var throwing = storage.Throw(first, fault);
        using var throwingToo = storage.Throw(second, new InvalidOperationException(second));

        Assert.Same(
            fault,
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.AttemptAsync(Token))
        );
    }

    [Theory]
    [InlineData("outbox", typeof(InvalidOperationException))]
    [InlineData("inbox", typeof(OperationCanceledException))]
    [InlineData("inbox batch", typeof(OperationCanceledException))]
    public async Task CancelledAttempt_WhoseListenerThrows_RecordsNothing(string role, Type thrown)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage(role, "accepted")
        {
            OnCall = async token =>
            {
                await caller.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };
        using var throwing = storage.Throw("stop", new InvalidOperationException("listener"));

        await Assert.ThrowsAsync(thrown, () => storage.AttemptAsync(caller.Token));

        Assert.Equal(["call"], storage.Steps);
    }

    private sealed class Store;

    // One message of the outbox or the inbox: "accepted" by the publisher or handler, "refused" by
    // it, or "unreadable". Lists the call of the consumer and the steps of the outcome.
    private sealed class Storage(string role, string message)
        : IMessagePublisher,
            IInboxHandler<Store>
    {
        public List<string> Steps { get; } = [];

        // What the recording of the outcome throws.
        public Exception? Unconfirmed { get; init; }

        private bool OfAnInbox { get; } = role.StartsWith("inbox", StringComparison.Ordinal);

        public Func<CancellationToken, Task> OnCall { get; init; } =
            _ =>
                message == "refused"
                    ? Task.FromException(new IOException("refused"))
                    : Task.CompletedTask;

        public string Payload { get; } = message == "unreadable" ? "{" : "{}";

        public ThrowingLogger Logger { get; } = new();

        // The dispatcher commits the outcome itself, the caller that of an inbox step.
        public IEnumerable<string> StepsOfTheOutcome =>
            [
                .. message == "unreadable" ? Array.Empty<string>() : ["call"],
                message switch
                {
                    "accepted" => "complete",
                    "refused" when OfAnInbox => "fail: processing-failed",
                    "refused" => "fail: publication-failed",
                    _ => "fail: materialization-failed",
                },
                .. OfAnInbox ? Array.Empty<string>() : ["commit"],
            ];

        public async Task<object> AttemptAsync(CancellationToken caller) =>
            role switch
            {
                "outbox" => await new Dispatcher(this).DispatchAsync(
                    new UnusedConnection(),
                    1,
                    caller
                ),
                _ => await new Processor(this).ProcessAsync(
                    new Transaction(this),
                    "orders",
                    this,
                    batchSize: role == "inbox batch" ? 2 : 1,
                    caller
                ),
            };

        public static bool IsOfTheMessage(Activity? span) =>
            MessageId.ToString().Equals(span?.GetTagItem("messaging.message.id"));

        public Task<bool> RecordAsync(string step)
        {
            Steps.Add(step);
            return Unconfirmed is null
                ? Task.FromResult(true)
                : Task.FromException<bool>(Unconfirmed);
        }

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
            CallAsync(cancellationToken);

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            CallAsync(cancellationToken);

        // Makes one diagnostic of the host throw until the returned value is disposed.
        public IDisposable? Throw(string diagnostic, Exception fault)
        {
            switch (diagnostic)
            {
                case "log":
                    Logger.Fault = fault;
                    return null;
                case "metrics" or "duration":
                    var measurements = new MeterListener
                    {
                        InstrumentPublished = (instrument, self) =>
                        {
                            if (
                                instrument.Name
                                == (
                                    diagnostic == "metrics"
                                        ? "gloaming.messaging.attempts"
                                        : "gloaming.messaging.attempt.duration"
                                )
                            )
                                self.EnableMeasurementEvents(instrument);
                        },
                    };
                    measurements.SetMeasurementEventCallback<long>((_, _, _, _) => throw fault);
                    measurements.SetMeasurementEventCallback<double>((_, _, _, _) => throw fault);
                    measurements.Start();
                    return measurements;
                case "current":
                    EventHandler<ActivityChangedEventArgs> subscriber = (_, change) =>
                    {
                        if (IsOfTheMessage(change.Current))
                            throw fault;
                    };
                    Activity.CurrentChanged += subscriber;
                    return new Subscription(() => Activity.CurrentChanged -= subscriber);
                default:
                    var spans = new ActivityListener
                    {
                        ShouldListenTo = source =>
                            source.Name == MessagingInstrumentation.ActivitySourceName,
                        Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                            diagnostic == "start"
                            && options.Tags?.Any(tag => tag.Key == "messaging.message.id") == true
                                ? throw fault
                                : ActivitySamplingResult.AllData,
                        ActivityStarted = span =>
                        {
                            if (diagnostic == "started" && IsOfTheMessage(span))
                                throw fault;
                        },
                        ActivityStopped = _ =>
                        {
                            if (diagnostic == "stop")
                                throw fault;
                        },
                    };
                    ActivitySource.AddActivityListener(spans);
                    return spans;
            }
        }

        private Task CallAsync(CancellationToken cancellationToken)
        {
            Steps.Add("call");
            return OnCall(cancellationToken);
        }
    }

    private sealed class Subscription(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    private sealed class ThrowingLogger : ILogger
    {
        public Exception? Fault { get; set; }

        public List<(LogLevel Level, object? MessageId, Exception? Exception)> Entries { get; } =
        [];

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
                (logLevel, values.FirstOrDefault(pair => pair.Key == "MessageId").Value, exception)
            );
            Activities.Add(Activity.Current);
            if (Fault is not null)
                throw Fault;
        }
    }

    private sealed class Dispatcher(Storage storage)
        : OutboxDispatcher<Store>(storage, new(), null, storage.Logger, null)
    {
        protected override ValueTask<DbTransaction> BeginTransactionAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new Transaction(storage));

        protected override Task<IReadOnlyList<RetainedOutgoing>> ClaimAsync(
            DbTransaction transaction,
            Guid leaseToken,
            int batchSize,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult<IReadOnlyList<RetainedOutgoing>>([
                new(
                    MessageId,
                    "orders",
                    "placed",
                    1,
                    storage.Payload,
                    null,
                    null,
                    null,
                    null,
                    null,
                    0,
                    0
                ),
            ]);

        protected override async Task<IReadOnlySet<Guid>> CompleteAsync(
            DbTransaction transaction,
            IReadOnlyList<Guid> messageIds,
            Guid leaseToken
        ) => await storage.RecordAsync("complete") ? messageIds.ToHashSet() : [];

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken,
            AccountedFailure failure
        ) => storage.RecordAsync("fail: " + failure.Code);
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
        ) =>
            Task.FromResult<IReadOnlyList<RetainedIncoming>>([
                new(
                    "billing",
                    MessageId,
                    0,
                    0,
                    "placed",
                    1,
                    storage.Payload,
                    null,
                    null,
                    null,
                    null,
                    null
                ),
            ]);

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery
        ) => storage.RecordAsync("complete");

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery,
            AccountedFailure failure
        ) => storage.RecordAsync("fail: " + failure.Code);
    }

    // Lists the commits after the first, which is that of the dispatcher's claim.
    private sealed class Transaction(Storage storage) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new UnusedConnection();

        public override void Commit()
        {
            if (storage.Steps.Count > 0)
                storage.Steps.Add("commit");
        }

        public override void Rollback() { }

        public override void Save(string savepointName) { }

        public override void Rollback(string savepointName) { }

        public override void Release(string savepointName) { }
    }
}
