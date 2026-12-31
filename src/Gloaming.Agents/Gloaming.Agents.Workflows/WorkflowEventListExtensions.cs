using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

/// <summary>Reads the pending request or the output from the events of a turn.</summary>
public static class WorkflowEventListExtensions
{
    /// <summary>
    /// Returns the request of one type that the turn raised, with the checkpoint to resume from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A request matches when its port declares exactly <typeparamref name="TRequest"/>, as in
    /// <see cref="NativeWorkflowExecution.ResumeAsync{TRequest, TResponse}"/>. The type of the
    /// response is only checked there.
    /// </para>
    /// <para>
    /// The events of a resume leave out a request that an earlier turn raised, also when it is
    /// still pending. Keep the ID of each request when it is raised.
    /// </para>
    /// <para>
    /// No checkpoint of the turn holds the request when the turn ran without checkpoints, or when
    /// an executor halted the workflow in the superstep that raised it.
    /// </para>
    /// </remarks>
    /// <typeparam name="TRequest">The data type of the request, as its port declares it.</typeparam>
    /// <param name="events">All events that the turn returned, in order.</param>
    /// <returns>
    /// The request, or <see langword="null"/> when the turn raised none of this type.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="events"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The turn raised several requests of this type, or no checkpoint of the turn holds the
    /// request.
    /// </exception>
    public static PendingWorkflowRequest<TRequest>? PendingRequest<TRequest>(
        this IReadOnlyList<WorkflowEvent> events
    )
    {
        ArgumentNullException.ThrowIfNull(events);

        ExternalRequest[] requests =
        [
            .. events
                .OfType<RequestInfoEvent>()
                .Select(x => x.Request)
                .Where(IsRequestOf<TRequest>),
        ];
        if (requests.Length == 0)
            return null;

        if (requests.Length > 1)
            throw new InvalidOperationException(
                $"The turn raised {requests.Length} requests of type {typeof(TRequest)}, not one. Read them from its events."
            );

        // A halt ends the events inside a superstep. The last completed one is then an earlier
        // one, whose checkpoint does not hold the request.
        if (
            events.OfType<SuperStepEvent>().LastOrDefault()
            is not SuperStepCompletedEvent { CompletionInfo.Checkpoint: { } checkpoint }
        )
            throw new InvalidOperationException(
                $"No checkpoint of this turn holds its request of type {typeof(TRequest)}. The turn ran without checkpoints, or its last superstep did not complete."
            );

        return new(requests[0].RequestId, checkpoint, requests[0].Data.As<TRequest>()!);
    }

    /// <summary>Returns the output of one reference type that the turn yielded.</summary>
    /// <remarks>
    /// The type of the data decides, not the type of the event: the response of an agent is an
    /// output too. Read several outputs of one type from the <see cref="WorkflowOutputEvent"/>s.
    /// </remarks>
    /// <typeparam name="TOutput">The type of the output, a base class or an interface of
    /// it.</typeparam>
    /// <param name="events">All events that the turn returned, in order.</param>
    /// <returns>
    /// The output, or <see langword="null"/> when the turn yielded none of this type.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="events"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The turn yielded several outputs of this
    /// type.</exception>
    public static TOutput? Output<TOutput>(this IReadOnlyList<WorkflowEvent> events)
        where TOutput : class => AtMostOneOutput<TOutput>(events) is [var output] ? output : null;

    // A resume matches by this too, so it accepts what PendingRequest returns.
    internal static bool IsRequestOf<TRequest>(ExternalRequest request) =>
        request.PortInfo.RequestType.IsMatch<TRequest>() && request.IsDataOfType<TRequest>();

    internal static TOutput[] AtMostOneOutput<TOutput>(IReadOnlyList<WorkflowEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        TOutput[] outputs =
        [
            .. events.OfType<WorkflowOutputEvent>().Select(x => x.Data).OfType<TOutput>(),
        ];
        if (outputs.Length > 1)
            throw new InvalidOperationException(
                $"The turn yielded {outputs.Length} outputs of type {typeof(TOutput)}, not one. Read them from its events."
            );

        return outputs;
    }
}
