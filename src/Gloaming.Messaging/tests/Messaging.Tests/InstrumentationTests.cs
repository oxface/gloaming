using System.Diagnostics;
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
    public void InstrumentationNames_ForHostSubscription_AreGloamingMessaging()
    {
        Assert.Equal("Gloaming.Messaging", MessagingInstrumentation.ActivitySourceName);
        Assert.Equal("Gloaming.Messaging", MessagingInstrumentation.MeterName);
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
            operation == "dispatch" ? "gloaming.outbox.dispatch" : "gloaming.inbox.process",
            span.OperationName
        );
        Assert.Equal(
            operation == "dispatch" ? ActivityKind.Internal : ActivityKind.Consumer,
            span.Kind
        );
        Assert.Equal(parent.SpanId, span.ParentSpanId);
        Assert.Same(parent, Activity.Current);
        Assert.Equal(Id.ToString(), span.GetTagItem("messaging.message.id"));
        Assert.Equal("conversation", span.GetTagItem("gloaming.messaging.correlation_id"));
        Assert.Equal("cause", span.GetTagItem("gloaming.messaging.causation_id"));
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
        Assert.Null(span.GetTagItem("gloaming.messaging.correlation_id"));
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
    public void Attempt_DisposedTwice_IsRecordedOnceAndRejectsLaterOutcomesAsDisposed()
    {
        using var probe = new MessagingTelemetryProbe();
        var attempt = MessagingInstrumentation.StartProcess(Id);
        attempt.Complete(MessagingCompletion.Processed);

        attempt.Dispose();
        attempt.Dispose();

        Assert.Single(probe.Spans);
        Assert.Equal(2, probe.Metrics.Count);
        Assert.Throws<ObjectDisposedException>(() =>
            attempt.Complete(MessagingCompletion.Processed)
        );
        Assert.Throws<ObjectDisposedException>(attempt.Cancel);
        Assert.Throws<ObjectDisposedException>(() => attempt.Fail(new TimeoutException()));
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

    [Fact]
    public void AttemptArgument_WhenNull_IsRejected()
    {
        Assert.Throws<ArgumentNullException>("message", () =>
            MessagingInstrumentation.StartDispatch(null!)
        );
        Assert.Throws<ArgumentNullException>("message", () =>
            MessagingInstrumentation.StartProcess(null!)
        );
        using var attempt = MessagingInstrumentation.StartDispatch(Id);
        Assert.Throws<ArgumentNullException>("failure", () => attempt.Fail(null!));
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
