using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json;
using Gloaming.Messaging.TestSupport;

namespace Gloaming.Messaging.Tests;

// The internal attempt type that the dispatcher and processor bases use emits the same native
// signals the PostgreSQL provider suites prove end to end. Names stay literal here so a renamed
// constant fails instead of following along.
public sealed class InstrumentationTests
{
    private const string Parent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";
    private static readonly Guid Id = Guid.Parse("3a3f0b8e-2f43-4d1c-9a43-7b1f5d0c6e21");

    public static TheoryData<string, string, string, ActivityStatusCode, string?> Outcomes =>
        new()
        {
            { "dispatch", "published", "published", ActivityStatusCode.Ok, null },
            { "dispatch", "claim_lost", "claim_lost", ActivityStatusCode.Error, null },
            { "dispatch", "cancel", "cancelled", ActivityStatusCode.Unset, null },
            {
                "dispatch",
                "fail",
                "failed",
                ActivityStatusCode.Error,
                "System.InvalidOperationException"
            },
            { "dispatch", "none", "failed", ActivityStatusCode.Unset, null },
            { "process", "processed", "processed", ActivityStatusCode.Ok, null },
            { "process", "cancel", "cancelled", ActivityStatusCode.Unset, null },
            {
                "process",
                "fail",
                "failed",
                ActivityStatusCode.Error,
                "System.InvalidOperationException"
            },
            { "process", "none", "failed", ActivityStatusCode.Unset, null },
        };

    [Fact]
    public void SourceAndMeter_ForHostSubscription_CarryThePackageVersion()
    {
        // The file version is the package version with a fourth part and no prerelease suffix; the
        // assembly version is fixed.
        string file = typeof(MessagingInstrumentation)
            .Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!
            .Version;

        Assert.Equal(file, MessagingInstrumentation.Activities.Version!.Split('-')[0] + ".0");
        Assert.Equal(file, MessagingInstrumentation.Duration.Meter.Version!.Split('-')[0] + ".0");
    }

    [Fact]
    public void Instruments_WhenPublishedToAListener_HaveTheirUnitDescriptionAndBuckets()
    {
        var published = new Dictionary<string, Instrument>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == "Gloaming.Messaging")
                    published.Add(instrument.Name, instrument);
            },
        };

        listener.Start();
        MessagingInstrumentation.StartProcess(Id).Dispose();

        Assert.Equal(3, published.Count);
        var attempts = published["gloaming.messaging.attempts"];
        Assert.Equal("{attempt}", attempts.Unit);
        Assert.False(string.IsNullOrWhiteSpace(attempts.Description));
        var duration = Assert.IsType<Histogram<double>>(
            published["gloaming.messaging.attempt.duration"]
        );
        Assert.Equal("s", duration.Unit);
        Assert.False(string.IsNullOrWhiteSpace(duration.Description));
        Assert.Equal(
            [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10],
            duration.Advice!.HistogramBucketBoundaries!
        );
        var size = Assert.IsType<Histogram<int>>(published["gloaming.messaging.batch.size"]);
        Assert.Equal("{message}", size.Unit);
        Assert.False(string.IsNullOrWhiteSpace(size.Description));
        Assert.Equal(
            [1, 2, 5, 10, 25, 50, 100, 250, 500, 1000],
            size.Advice!.HistogramBucketBoundaries!
        );
    }

    [Theory]
    [InlineData("dispatch")]
    [InlineData("process")]
    public void EnvelopeAttempt_UnderACallerActivity_IsTaggedWithTheMessageIdsAndLinkedToTheRetainedTrace(
        string operation
    )
    {
        using var probe = new MessagingTelemetryProbe();
        using var parent = new Activity("caller").Start();

        using (Start(operation, envelope: true))
        {
            Assert.NotSame(parent, Activity.Current);
            Assert.Equal(parent.SpanId, Activity.Current!.ParentSpanId);
        }

        var span = Assert.Single(probe.Spans);
        Assert.Equal(
            operation == "dispatch"
                ? "gloaming.messaging.outbox.dispatch"
                : "gloaming.messaging.inbox.process",
            span.OperationName
        );
        Assert.Equal(
            operation == "dispatch" ? ActivityKind.Internal : ActivityKind.Consumer,
            span.Kind
        );
        Assert.Equal(parent.SpanId, span.ParentSpanId);
        Assert.Same(parent, Activity.Current);
        Assert.Equal(Id.ToString(), span.GetTagItem("messaging.message.id"));
        Assert.Equal("conversation", span.GetTagItem("messaging.message.conversation_id"));
        Assert.Equal("cause", span.GetTagItem("gloaming.messaging.causation_id"));
        Assert.Equal(operation, span.GetTagItem("messaging.operation.name"));
        Assert.Equal(
            [
                "gloaming.messaging.causation_id",
                "gloaming.messaging.result",
                "messaging.message.conversation_id",
                "messaging.message.id",
                "messaging.operation.name",
            ],
            span.TagObjects.Select(tag => tag.Key).Order(StringComparer.Ordinal)
        );
        var link = Assert.Single(span.Links).Context;
        Assert.Equal(link, Assert.Single(probe.SamplingLinks).Context);
        Assert.Equal(ActivityTraceId.CreateFromString(Parent.AsSpan(3, 32)), link.TraceId);
        Assert.Equal(ActivitySpanId.CreateFromString(Parent.AsSpan(36, 16)), link.SpanId);
        Assert.Equal("proof=retained", link.TraceState);
        Assert.True(link.IsRemote);
    }

    [Theory]
    [InlineData("dispatch")]
    [InlineData("process")]
    public void Attempt_WithOnlyAMessageId_HasNoCorrelationTagCausationTagOrTraceLink(
        string operation
    )
    {
        using var probe = new MessagingTelemetryProbe();

        Start(operation, envelope: false).Dispose();

        var span = Assert.Single(probe.Spans);
        Assert.Equal(Id.ToString(), span.GetTagItem("messaging.message.id"));
        Assert.Null(span.GetTagItem("messaging.message.conversation_id"));
        Assert.Null(span.GetTagItem("gloaming.messaging.causation_id"));
        Assert.Empty(span.Links);
        Assert.Empty(probe.SamplingLinks);
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void Attempt_WithOrWithoutAnOutcome_RecordsItsResultOnSpanAndMetricsAndItsStatusOnTheSpan(
        string operation,
        string action,
        string result,
        ActivityStatusCode status,
        string? errorType
    )
    {
        using var probe = new MessagingTelemetryProbe();

        using (var attempt = Start(operation, envelope: true))
        {
            switch (action)
            {
                case "published":
                    attempt.Complete(MessagingCompletion.Published);
                    break;
                case "claim_lost":
                    attempt.Complete(MessagingCompletion.ClaimLost);
                    break;
                case "processed":
                    attempt.Complete(MessagingCompletion.Processed);
                    break;
                case "cancel":
                    attempt.Cancel();
                    break;
                case "fail":
                    attempt.Fail(new InvalidOperationException("retained value"));
                    break;
            }
        }

        var span = Assert.Single(probe.Spans);
        Assert.Equal(result, span.GetTagItem("gloaming.messaging.result"));
        Assert.Equal(status, span.Status);
        Assert.Null(span.StatusDescription);
        Assert.Equal(errorType, span.GetTagItem("error.type"));
        var metrics = probe.Metrics.ToArray();
        Assert.Equal(2, metrics.Length);
        Assert.All(metrics, metric =>
        {
            Assert.Equal(operation, metric.Operation);
            Assert.Equal(result, metric.Result);
        });
        Assert.Equal(
            1.0,
            Assert.Single(metrics, m => m.Instrument == "gloaming.messaging.attempts").Value
        );
        Assert.True(
            Assert.Single(metrics, m => m.Instrument == "gloaming.messaging.attempt.duration").Value
                >= 0
        );
    }

    [Theory]
    [InlineData("dispatch", (int)MessagingCompletion.Processed)]
    [InlineData("process", (int)MessagingCompletion.Published)]
    [InlineData("process", (int)MessagingCompletion.ClaimLost)]
    [InlineData("dispatch", 0)]
    [InlineData("process", 4)]
    public void Completion_NotValidForTheOperation_IsRejectedAndTheAttemptEndsAsFailed(
        string operation,
        int completion
    )
    {
        using var probe = new MessagingTelemetryProbe();

        using (var attempt = Start(operation, envelope: true))
        {
            var failure = Assert.Throws<ArgumentOutOfRangeException>(() =>
                attempt.Complete((MessagingCompletion)completion)
            );
            Assert.Equal("completion", failure.ParamName);
        }

        var span = Assert.Single(probe.Spans);
        Assert.Equal("failed", span.GetTagItem("gloaming.messaging.result"));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Fact]
    public void Attempt_DisposedTwice_IsRecordedOnce()
    {
        using var probe = new MessagingTelemetryProbe();
        var attempt = MessagingInstrumentation.StartProcess(Id);
        attempt.Complete(MessagingCompletion.Processed);

        attempt.Dispose();
        attempt.Dispose();

        Assert.Single(probe.Spans);
        Assert.Equal(2, probe.Metrics.Count);
    }

    [Fact]
    public void Metrics_WhenNoListenerSamplesTheSpan_AreStillRecorded()
    {
        using var probe = new MessagingTelemetryProbe(ActivitySamplingResult.None);

        using (var attempt = MessagingInstrumentation.StartDispatch(Id))
        {
            Assert.Null(Activity.Current);
            attempt.Complete(MessagingCompletion.Published);
        }

        Assert.Empty(probe.Spans);
        Assert.Equal(2, probe.Metrics.Count);
        Assert.All(probe.Metrics, metric => Assert.Equal("published", metric.Result));
    }

    private static MessagingAttempt Start(string operation, bool envelope)
    {
        using var payload = JsonDocument.Parse("{}");
        return (operation, envelope) switch
        {
            ("dispatch", true) => MessagingInstrumentation.StartDispatch(
                new OutgoingMessage(
                    Id,
                    "route",
                    "proof",
                    1,
                    payload.RootElement,
                    correlationId: "conversation",
                    causationId: "cause",
                    traceParent: Parent,
                    traceState: "proof=retained"
                )
            ),
            ("process", true) => MessagingInstrumentation.StartProcess(
                new IncomingMessage(
                    Id,
                    "producer",
                    "proof",
                    1,
                    payload.RootElement,
                    correlationId: "conversation",
                    causationId: "cause",
                    traceParent: Parent,
                    traceState: "proof=retained"
                )
            ),
            ("dispatch", false) => MessagingInstrumentation.StartDispatch(Id),
            ("process", false) => MessagingInstrumentation.StartProcess(Id),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }
}
