using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Workflows;

/// <summary>Bounded native in-process turns; graph, admission, head selection and transaction remain caller-owned.</summary>
public static class NativeWorkflowExecution
{
    /// <summary>Constructs MAF's JSON checkpoint manager over the selected native store.</summary>
    /// <remarks>
    /// <para>
    /// The pinned MAF version writes the checkpoint with its own serializer options: camelCase
    /// property names, case-insensitive property matching, null values omitted and numbers
    /// readable from strings.
    /// When <see cref="JsonSerializer.IsReflectionEnabledByDefault"/> is <see langword="true"/>,
    /// those options also resolve consumer messages, request and response payloads and executor
    /// state; the selected options are not consulted for them and do not change stored names.
    /// </para>
    /// <para>
    /// MAF uses the selected options only for types its own options cannot resolve, and applies
    /// their <see cref="JsonSerializerOptions.AllowOutOfOrderMetadataProperties"/> value to its
    /// own reader. When <paramref name="serializerOptions"/> is <see langword="null"/>, the selected
    /// options are <see cref="JsonSerializerDefaults.Web"/> with
    /// <see cref="DefaultJsonTypeInfoResolver"/> metadata and out-of-order metadata allowed.
    /// </para>
    /// <para>
    /// Restore retained checkpoints with options compatible with those that wrote them. Without
    /// out-of-order metadata, MAF rejects a checkpoint whose <c>$type</c> property is no longer
    /// first. For types the selected options serialize, a different naming policy or converter
    /// changes the stored form.
    /// </para>
    /// </remarks>
    /// <param name="store">The native checkpoint store.</param>
    /// <param name="serializerOptions">
    /// MAF's custom serializer options, or <see langword="null"/> for the defaults above.
    /// </param>
    /// <returns>A native checkpoint manager.</returns>
    public static CheckpointManager Checkpoints(
        ICheckpointStore<JsonElement> store,
        JsonSerializerOptions? serializerOptions = null
    )
    {
        ArgumentNullException.ThrowIfNull(store);

        return CheckpointManager.CreateJson(
            store,
            serializerOptions
                ?? new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
                    AllowOutOfOrderMetadataProperties = true,
                }
        );
    }

    /// <summary>Starts with the declared input type and drains through the native pending-request halt.</summary>
    /// <remarks>
    /// A failure the workflow reports throws <see cref="WorkflowTurnFailedException"/>, except a
    /// reported <see cref="OperationCanceledException"/> after the caller's token is cancelled,
    /// which surfaces as the caller's cancellation. Every other exception keeps its type.
    /// A failed or cancelled turn requests native cancellation. Disposal is awaited and can be
    /// delayed by executors that do not cooperate. A turn failure takes precedence over failures
    /// when requesting cancellation or disposing the run. After successful drain and disposal,
    /// caller cancellation is checked before returning events.
    /// </remarks>
    public static async Task<IReadOnlyList<WorkflowEvent>> StartAsync<TInput>(
        Workflow graph,
        TInput input,
        CheckpointManager checkpoints,
        IWorkflowEventObserver? observer = null,
        CancellationToken cancellationToken = default
    )
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(checkpoints);
        cancellationToken.ThrowIfCancellationRequested();

        var run = await InProcessExecution.RunStreamingAsync(
            graph,
            input,
            checkpoints,
            cancellationToken: cancellationToken
        );
        return await Turn(run, () => Drain(run, observer, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Starts with the declared input type without checkpointing and drains through the native pending-request halt.
    /// </summary>
    /// <remarks>
    /// Pending requests are not answered or retained. Failure, cancellation and disposal follow
    /// the same rule as <see cref="StartAsync{TInput}"/>.
    /// </remarks>
    public static async Task<IReadOnlyList<WorkflowEvent>> StartWithoutCheckpointsAsync<TInput>(
        Workflow graph,
        TInput input,
        IWorkflowEventObserver? observer = null,
        CancellationToken cancellationToken = default
    )
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        var run = await InProcessExecution.RunStreamingAsync(
            graph,
            input,
            cancellationToken: cancellationToken
        );
        return await Turn(run, () => Drain(run, observer, cancellationToken), cancellationToken);
    }

    /// <summary>Restores the selected checkpoint, answers only the matching native typed request and returns continuation events.</summary>
    /// <remarks>
    /// Failure, cancellation and disposal follow the same rule as <see cref="StartAsync{TInput}"/>.
    /// </remarks>
    public static async Task<IReadOnlyList<WorkflowEvent>> ResumeAsync<TRequest, TResponse>(
        Workflow graph,
        CheckpointInfo head,
        CheckpointManager checkpoints,
        string requestId,
        TResponse response,
        IWorkflowEventObserver? observer = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        cancellationToken.ThrowIfCancellationRequested();

        var run = await InProcessExecution.ResumeStreamingAsync(
            graph,
            head,
            checkpoints,
            cancellationToken: cancellationToken
        );
        return await Turn(run, Continue, cancellationToken);

        async Task<IReadOnlyList<WorkflowEvent>> Continue()
        {
            var waiting = await Drain(run, observer, cancellationToken);
            var request = waiting
                .OfType<RequestInfoEvent>()
                .Select(x => x.Request)
                .SingleOrDefault(x =>
                    x.RequestId == requestId
                    && x.PortInfo.RequestType.IsMatch<TRequest>()
                    && x.PortInfo.ResponseType.IsMatch<TResponse>()
                    && x.IsDataOfType<TRequest>()
                )
                ?? throw new InvalidOperationException(
                    "The selected typed request is not pending at this checkpoint."
                );
            await run.SendResponseAsync(request.CreateResponse(response));
            return await Drain(run, observer, cancellationToken);
        }
    }

    // The one turn rule: a failed or cancelled turn requests native cancellation, the turn's own
    // failure stays primary over cancellation and disposal failures, a disposal failure after a
    // successful turn fails it, and caller cancellation observed through disposal prevents a
    // successful return.
    private static async Task<IReadOnlyList<WorkflowEvent>> Turn(
        StreamingRun run,
        Func<Task<IReadOnlyList<WorkflowEvent>>> body,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<WorkflowEvent> events;
        bool failed = false;
        try
        {
            events = await body();
        }
        catch
        {
            failed = true;
            try
            {
                await run.CancelRunAsync();
            }
            catch
            {
                // A native cancellation callback must not replace the turn failure.
            }

            throw;
        }
        finally
        {
            try
            {
                await run.DisposeAsync();
            }
            catch when (failed)
            {
                // Keep the turn failure primary if native cleanup also fails.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return events;
    }

    private static async Task<IReadOnlyList<WorkflowEvent>> Drain(
        StreamingRun run,
        IWorkflowEventObserver? observer,
        CancellationToken cancellationToken
    )
    {
        var events = new List<WorkflowEvent>();
        await foreach (
            var item in run.WatchStreamAsync(blockOnPendingRequest: false, cancellationToken)
        )
        {
            observer?.OnEvent(item);
            if (item is WorkflowErrorEvent error)
                throw Failed(null, error.Exception, cancellationToken);

            if (item is ExecutorFailedEvent failed)
                throw Failed(failed.ExecutorId, failed.Data, cancellationToken);

            events.Add(item);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return events;
    }

    // A cancelled caller sees its own cancellation, even when the native run reports the
    // cancellation as a failure; every other reported failure is wrapped.
    private static WorkflowTurnFailedException Failed(
        string? executorId,
        Exception? native,
        CancellationToken cancellationToken
    )
    {
        if (native is OperationCanceledException)
            cancellationToken.ThrowIfCancellationRequested();

        return new WorkflowTurnFailedException(executorId, native);
    }
}
