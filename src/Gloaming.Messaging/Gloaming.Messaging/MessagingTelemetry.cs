using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Gloaming.Messaging;

// The operation an attempt instruments; its span name, kind and metric tag are mapped below.
internal enum MessagingOperation
{
    Dispatch = 1,
    Process = 2,
}

// The successful end of an attempt, recorded as the gloaming.messaging.result tag.
internal enum MessagingCompletion
{
    Published = 1,
    ClaimLost = 2,
    Processed = 3,
}

// Native instrumentation shared by callable operations, independently of hosted workers/exporters.
internal static class MessagingTelemetry
{
    private static readonly ActivitySource Activities = new("Gloaming.Messaging");
    private static readonly Meter Measurements = new("Gloaming.Messaging");
    private static readonly Counter<long> Attempts = Measurements.CreateCounter<long>(
        "gloaming.messaging.attempts",
        "{attempt}"
    );
    private static readonly Histogram<double> Duration = Measurements.CreateHistogram<double>(
        "gloaming.messaging.attempt.duration",
        "s"
    );

    internal sealed class Attempt : IDisposable
    {
        private readonly Activity? activity;
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly string operation;
        private string result = "failed";

        internal Attempt(
            MessagingOperation operation,
            Guid messageId,
            string? correlationId,
            string? causationId,
            string? traceParent,
            string? traceState
        )
        {
            (this.operation, string name, var kind) = operation switch
            {
                MessagingOperation.Dispatch => (
                    "dispatch",
                    "gloaming.outbox.dispatch",
                    ActivityKind.Internal
                ),
                MessagingOperation.Process => (
                    "process",
                    "gloaming.inbox.process",
                    ActivityKind.Consumer
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };

            // Supply links at creation so samplers can inspect the retained relationship.
            ActivityLink[]? links = ActivityContext.TryParse(
                traceParent,
                traceState,
                isRemote: true,
                out var upstream
            )
                ? [new(upstream)]
                : null;
            activity = Activities.StartActivity(
                name,
                kind,
                Activity.Current?.Context ?? default,
                new ActivityTagsCollection
                {
                    ["messaging.message.id"] = messageId.ToString(),
                    ["gloaming.messaging.correlation_id"] = correlationId,
                    ["gloaming.messaging.causation_id"] = causationId,
                },
                links
            );
        }

        internal void Complete(MessagingCompletion completion)
        {
            result = completion switch
            {
                MessagingCompletion.Published => "published",
                MessagingCompletion.ClaimLost => "claim_lost",
                MessagingCompletion.Processed => "processed",
                _ => throw new ArgumentOutOfRangeException(nameof(completion)),
            };
            activity?.SetStatus(
                completion == MessagingCompletion.ClaimLost
                    ? ActivityStatusCode.Error
                    : ActivityStatusCode.Ok
            );
        }

        internal void Cancel() => result = "cancelled";

        internal void Fail(Exception failure)
        {
            result = "failed";
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", failure.GetType().FullName);
        }

        public void Dispose()
        {
            activity?.SetTag("gloaming.messaging.result", result);
            // Measurement still occurs when tracing has no listener or is sampled out.
            var tags = new TagList { { "operation", operation }, { "result", result } };
            Attempts.Add(1, tags);
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
            activity?.Dispose();
        }
    }
}
