using System.Diagnostics;

namespace Gloaming.Messaging;

/// <summary>
/// One instrumented dispatch or processing attempt, started by
/// <see cref="MessagingInstrumentation"/>.
/// </summary>
/// <remarks>
/// <para>
/// Record the outcome with <see cref="Complete"/>, <see cref="Cancel"/> or <see cref="Fail"/> once
/// it is known, then dispose the attempt. The outcome sets the <c>gloaming.messaging.result</c>
/// span attribute and metric tag; an attempt disposed without one records <c>failed</c>. Disposal
/// ends the span, adds one to the <c>gloaming.messaging.attempts</c> counter and records the
/// elapsed seconds in the <c>gloaming.messaging.attempt.duration</c> histogram. The metrics carry
/// only that tag and <c>messaging.operation.name</c>, never message or tenant identities.
/// </para>
/// <para>
/// Metrics are recorded even when no listener samples the span. The span is the current activity
/// from start until disposal on the asynchronous flow that starts the attempt, as with a
/// <see langword="using"/> declaration. A dispatch starts an attempt on one flow and ends it on
/// another, where <see cref="Resume"/> makes the span current. An attempt is not thread-safe.
/// Disposal records the attempt once; a later disposal does nothing, so record the outcome first.
/// </para>
/// <para>
/// An attempt also exists when a listener threw at its start, so that it is ended and counted like
/// any other. <see cref="StartFault"/> holds what the listener threw. The caller decides whether the
/// attempt goes on, and reports the fault in either case.
/// </para>
/// </remarks>
internal sealed class MessagingAttempt : IDisposable
{
    private readonly Activity? _outer = Activity.Current;
    private readonly Activity? _activity;
    private readonly DiagnosticSteps _start = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Operation _operation;
    private string _result = "failed";
    private bool _disposed;

    private string OperationName => _operation == Operation.Dispatch ? "dispatch" : "process";

    internal enum Operation
    {
        Dispatch = 1,
        Process = 2,
    }

    internal MessagingAttempt(
        Operation operation,
        Guid messageId,
        string? correlationId,
        string? causationId,
        string? traceParent,
        string? traceState
    )
    {
        _operation = operation;

        // Supply links at creation so that samplers can see the link.
        ActivityLink[]? links = ActivityContext.TryParse(
            traceParent,
            traceState,
            isRemote: true,
            out var upstream
        )
            ? [new(upstream)]
            : null;
        // Created and then started: a listener that throws at the start would otherwise keep the
        // started span from the attempt, which has to end it.
        Activity? activity = null;
        _start.Run(() =>
        {
            activity = MessagingInstrumentation.Activities.CreateActivity(
                operation == Operation.Dispatch
                    ? "gloaming.messaging.outbox.dispatch"
                    : "gloaming.messaging.inbox.process",
                operation == Operation.Dispatch ? ActivityKind.Internal : ActivityKind.Consumer,
                _outer?.Context ?? default,
                new ActivityTagsCollection
                {
                    ["messaging.operation.name"] = OperationName,
                    ["messaging.message.id"] = messageId.ToString(),
                    ["messaging.message.conversation_id"] = correlationId,
                    ["gloaming.messaging.causation_id"] = causationId,
                },
                links
            );
            activity?.Start();
        });
        _activity = activity;
    }

    /// <summary>What a telemetry listener threw as the attempt started, or null.</summary>
    public Exception? StartFault => _start.Faults is [var fault, ..] ? fault : null;

    /// <summary>Throws <see cref="StartFault"/>, if there is one.</summary>
    public void ThrowStartFault() => _start.ThrowFirstFault();

    /// <summary>Records that the attempt finished with <paramref name="completion"/>.</summary>
    /// <remarks>
    /// <see cref="MessagingCompletion.ClaimLost"/> sets the span status to
    /// <see cref="ActivityStatusCode.Error"/>; the other completions set
    /// <see cref="ActivityStatusCode.Ok"/>.
    /// </remarks>
    /// <param name="completion">
    /// <see cref="MessagingCompletion.Published"/> or <see cref="MessagingCompletion.ClaimLost"/>
    /// for a dispatch; <see cref="MessagingCompletion.Processed"/> for processing.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="completion"/> is undefined or doesn't belong to the attempt's operation.
    /// </exception>
    public void Complete(MessagingCompletion completion)
    {
        _result = (_operation, completion) switch
        {
            (Operation.Dispatch, MessagingCompletion.Published) => "published",
            (Operation.Dispatch, MessagingCompletion.ClaimLost) => "claim_lost",
            (Operation.Process, MessagingCompletion.Processed) => "processed",
            _ => throw new ArgumentOutOfRangeException(
                nameof(completion),
                completion,
                "The completion is not defined for this attempt's operation."
            ),
        };
        _activity?.SetStatus(
            completion == MessagingCompletion.ClaimLost
                ? ActivityStatusCode.Error
                : ActivityStatusCode.Ok
        );
    }

    /// <summary>Records that the caller's cancellation ended the attempt.</summary>
    /// <remarks>The result is <c>cancelled</c>; the span status is left unset.</remarks>
    public void Cancel()
    {
        _result = "cancelled";
    }

    /// <summary>Records that <paramref name="failure"/> ended the attempt.</summary>
    /// <remarks>
    /// The result is <c>failed</c>, the span status is <see cref="ActivityStatusCode.Error"/> and
    /// the span's <c>error.type</c> attribute is the full name of the failure's type. The message
    /// isn't recorded, because it can describe stored values.
    /// </remarks>
    /// <param name="failure">The exception that ends this attempt.</param>
    public void Fail(Exception failure)
    {
        _result = "failed";
        _activity?.SetStatus(ActivityStatusCode.Error);
        _activity?.SetTag("error.type", failure.GetType().FullName);
    }

    /// <summary>Makes the span the current activity of this flow too, until the returned value is
    /// disposed.</summary>
    /// <param name="diagnostics">Keeps what a subscriber to the current activity throws as
    /// the span becomes current or stops being it. The change happens all the same.</param>
    /// <returns>Restores the activity that was current.</returns>
    public ResumedActivity Resume(DiagnosticSteps diagnostics) => new(_activity, diagnostics);

    /// <summary>Records the attempt's metrics, ends the span and makes the activity before it
    /// current again, once.</summary>
    /// <remarks>Does all of it also when a listener throws, then throws the first listener's
    /// exception and drops the others. <see cref="StartFault"/> isn't among them.</remarks>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _activity?.SetTag("gloaming.messaging.result", _result);
        // Measurement still occurs when tracing has no listener or is sampled out.
        var tags = new TagList
        {
            { "messaging.operation.name", OperationName },
            { "gloaming.messaging.result", _result },
        };
        var diagnostics = new DiagnosticSteps();
        diagnostics.Run(() => MessagingInstrumentation.Attempts.Add(1, tags));
        diagnostics.Run(() =>
            MessagingInstrumentation.Duration.Record(
                Stopwatch.GetElapsedTime(_started).TotalSeconds,
                tags
            )
        );
        diagnostics.Run(() => _activity?.Dispose());
        // .NET leaves the ended span current when a listener throws at the end.
        if (_activity is not null && Activity.Current == _activity)
            diagnostics.Run(() => Activity.Current = _outer);

        diagnostics.ThrowFirstFault();
    }

    /// <summary>A span that is current again; without one, nothing changes.</summary>
    internal readonly struct ResumedActivity : IDisposable
    {
        private readonly Activity? _outer = Activity.Current;
        private readonly DiagnosticSteps _diagnostics;

        internal ResumedActivity(Activity? resumed, DiagnosticSteps diagnostics)
        {
            _diagnostics = diagnostics;
            if (resumed is not null)
                diagnostics.Run(() => Activity.Current = resumed);
        }

        public void Dispose()
        {
            var outer = _outer;
            _diagnostics.Run(() => Activity.Current = outer);
        }
    }
}
