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
/// span attribute and the <c>result</c> metric tag; an attempt disposed without one records
/// <c>failed</c>. Disposal ends the span, adds one to the
/// <c>gloaming.messaging.attempts</c> counter and records the elapsed seconds in the
/// <c>gloaming.messaging.attempt.duration</c> histogram. The metrics carry only the
/// <c>operation</c> and <c>result</c> tags, never message or tenant identities.
/// </para>
/// <para>
/// Metrics are recorded even when no listener samples the span. The span is the current activity
/// from start until disposal, so start and dispose the attempt on the same asynchronous flow, as
/// with a <see langword="using"/> declaration. An attempt is not thread-safe. Disposal records the
/// attempt once; later disposal does nothing, and a later outcome throws.
/// </para>
/// </remarks>
internal sealed class MessagingAttempt : IDisposable
{
    private readonly Activity? activity;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly Operation operation;
    private string result = "failed";
    private bool disposed;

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
        this.operation = operation;

        // Supply links at creation so samplers can inspect the retained relationship.
        ActivityLink[]? links = ActivityContext.TryParse(
            traceParent,
            traceState,
            isRemote: true,
            out var upstream
        )
            ? [new(upstream)]
            : null;
        activity = MessagingInstrumentation.Activities.StartActivity(
            operation == Operation.Dispatch ? "gloaming.outbox.dispatch" : "gloaming.inbox.process",
            operation == Operation.Dispatch ? ActivityKind.Internal : ActivityKind.Consumer,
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
    /// <exception cref="ObjectDisposedException">The attempt was disposed.</exception>
    public void Complete(MessagingCompletion completion)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        result = (operation, completion) switch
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
        activity?.SetStatus(
            completion == MessagingCompletion.ClaimLost
                ? ActivityStatusCode.Error
                : ActivityStatusCode.Ok
        );
    }

    /// <summary>Records that the caller's cancellation ended the attempt.</summary>
    /// <remarks>The result is <c>cancelled</c>; the span status is left unset.</remarks>
    /// <exception cref="ObjectDisposedException">The attempt was disposed.</exception>
    public void Cancel()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        result = "cancelled";
    }

    /// <summary>Records that <paramref name="failure"/> ended the attempt.</summary>
    /// <remarks>
    /// The result is <c>failed</c>, the span status is <see cref="ActivityStatusCode.Error"/> and
    /// the span's <c>error.type</c> attribute is the full name of the failure's type. The message
    /// isn't recorded, because it can describe retained values.
    /// </remarks>
    /// <param name="failure">The exception the provider propagates for this attempt.</param>
    /// <exception cref="ArgumentNullException"><paramref name="failure"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The attempt was disposed.</exception>
    public void Fail(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ObjectDisposedException.ThrowIf(disposed, this);
        result = "failed";
        activity?.SetStatus(ActivityStatusCode.Error);
        activity?.SetTag("error.type", failure.GetType().FullName);
    }

    /// <summary>Ends the span and records the attempt's metrics once.</summary>
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        activity?.SetTag("gloaming.messaging.result", result);
        // Measurement still occurs when tracing has no listener or is sampled out.
        var tags = new TagList
        {
            { "operation", operation == Operation.Dispatch ? "dispatch" : "process" },
            { "result", result },
        };
        MessagingInstrumentation.Attempts.Add(1, tags);
        MessagingInstrumentation.Duration.Record(
            Stopwatch.GetElapsedTime(started).TotalSeconds,
            tags
        );
        activity?.Dispose();
    }
}
