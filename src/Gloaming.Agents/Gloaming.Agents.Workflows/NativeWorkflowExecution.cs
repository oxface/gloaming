using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Workflows;

/// <summary>Runs one turn of a Microsoft Agent Framework workflow in process.</summary>
/// <remarks>
/// A turn starts or resumes the workflow and reads its events until it has a pending request or
/// ends. The caller owns the workflow graph, the decision who may run it, the choice of the
/// checkpoint to resume and any transaction.
/// </remarks>
public static class NativeWorkflowExecution
{
    private static readonly JsonSerializerOptions DefaultSerializerOptions = new(
        JsonSerializerDefaults.Web
    )
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        AllowOutOfOrderMetadataProperties = true,
    };

    /// <summary>Creates MAF's JSON checkpoint manager over a checkpoint store.</summary>
    /// <remarks>
    /// <para>
    /// The options are passed to MAF as its custom serializer options. MAF decides which values
    /// they serialize, so they need not change the stored property names. See the
    /// <see href="https://learn.microsoft.com/agent-framework/workflows/checkpoints">MAF checkpoint
    /// documentation</see>
    /// and this package's README.
    /// </para>
    /// <para>
    /// Allow out-of-order metadata in options you pass: a checkpoint whose <c>$type</c> property a
    /// store has moved from first place is otherwise refused. Restore stored checkpoints with
    /// options compatible with those that wrote them.
    /// </para>
    /// </remarks>
    /// <param name="store">The store that keeps the checkpoints.</param>
    /// <param name="serializerOptions">
    /// MAF's custom serializer options, or <see langword="null"/> for
    /// <see cref="JsonSerializerDefaults.Web"/> with <see cref="DefaultJsonTypeInfoResolver"/>
    /// metadata and out-of-order metadata allowed.
    /// </param>
    /// <returns>A MAF checkpoint manager.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> is null.</exception>
    public static CheckpointManager Checkpoints(
        ICheckpointStore<JsonElement> store,
        JsonSerializerOptions? serializerOptions = null
    )
    {
        ArgumentNullException.ThrowIfNull(store);

        return CheckpointManager.CreateJson(store, serializerOptions ?? DefaultSerializerOptions);
    }

    /// <summary>
    /// Starts a workflow with checkpoints and returns its events once it has a pending request or
    /// ends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A failure the workflow reports throws <see cref="WorkflowTurnFailedException"/>, except a
    /// reported <see cref="OperationCanceledException"/> after the caller's token is cancelled,
    /// which surfaces as the caller's cancellation. Every other exception keeps its type.
    /// A failed or cancelled turn asks MAF to cancel the run. Disposal is awaited and can be
    /// delayed by executors that do not cooperate. A turn failure takes precedence over failures
    /// when requesting cancellation or disposing the run. After the events were read and the run
    /// disposed, caller cancellation is checked before returning events.
    /// </para>
    /// <para>
    /// MAF decides by <typeparamref name="TInput"/>, not by the runtime type, whether the start
    /// executor accepts the input. An input that it does not accept is refused before a handler
    /// runs or a checkpoint is saved. A workflow that starts with a request port or a sub-workflow
    /// takes every type, so its input is never refused, even if nothing in it handles the type.
    /// </para>
    /// <para>
    /// After a refusal, as after any other start, a graph that holds an executor instance without
    /// <see cref="IResettableExecutor"/> cannot be started again, unless the instance is declared
    /// shareable across runs. Build the graph anew.
    /// </para>
    /// </remarks>
    /// <typeparam name="TInput">
    /// The declared type of the input. Unless the start executor takes every type, it must handle
    /// this type, a base class or an interface of it.
    /// </typeparam>
    /// <param name="graph">The workflow to run.</param>
    /// <param name="input">The workflow's input.</param>
    /// <param name="checkpoints">Saves the checkpoints of the run.</param>
    /// <param name="observer">Optionally receives each event as it is read.</param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <returns>The turn's events, in order.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="graph"/>, <paramref name="input"/> or <paramref name="checkpoints"/> is
    /// null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The start executor does not accept an input of type <typeparamref name="TInput"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another run holds the workflow
    /// instance.</exception>
    /// <exception cref="WorkflowTurnFailedException">The workflow reported a failure.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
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
        return await Turn(
            run,
            () => DrainStart(run, graph, input, observer, cancellationToken),
            cancellationToken
        );
    }

    /// <summary>
    /// Starts a workflow without checkpoints and returns its events once it has a pending request
    /// or ends.
    /// </summary>
    /// <remarks>
    /// Pending requests are neither answered nor saved. Failure, cancellation and disposal follow
    /// the same rule as <see cref="StartAsync{TInput}"/>, and so do the refusal of an input and
    /// starting the same graph again.
    /// </remarks>
    /// <typeparam name="TInput">
    /// The declared type of the input. Unless the start executor takes every type, it must handle
    /// this type, a base class or an interface of it.
    /// </typeparam>
    /// <param name="graph">The workflow to run.</param>
    /// <param name="input">The workflow's input.</param>
    /// <param name="observer">Optionally receives each event as it is read.</param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <returns>The turn's events, in order.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="graph"/> or <paramref name="input"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The start executor does not accept an input of type <typeparamref name="TInput"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another run holds the workflow
    /// instance.</exception>
    /// <exception cref="WorkflowTurnFailedException">The workflow reported a failure.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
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
        return await Turn(
            run,
            () => DrainStart(run, graph, input, observer, cancellationToken),
            cancellationToken
        );
    }

    /// <summary>
    /// Restores a checkpoint, answers its pending request and returns the events that follow.
    /// </summary>
    /// <remarks>
    /// Only a pending request with this ID and with exactly these request and response types is
    /// answered. The returned events leave out those of the restoration. Failure, cancellation and
    /// disposal follow the same rule as <see cref="StartAsync{TInput}"/>.
    /// </remarks>
    /// <typeparam name="TRequest">The data type of the pending request.</typeparam>
    /// <typeparam name="TResponse">The type of the answer that the request expects.</typeparam>
    /// <param name="graph">The workflow that wrote the checkpoint.</param>
    /// <param name="head">The checkpoint to resume from, which the caller chose.</param>
    /// <param name="checkpoints">Reads the checkpoint and saves the following ones.</param>
    /// <param name="requestId">The ID of the pending request.</param>
    /// <param name="response">The answer to the request.</param>
    /// <param name="observer">Optionally receives each event as it is read.</param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <returns>The events after the answer, in order.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="graph"/>, <paramref name="head"/>, <paramref name="checkpoints"/> or
    /// <paramref name="requestId"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="requestId"/> is blank.</exception>
    /// <exception cref="InvalidOperationException">
    /// The request is not pending at this checkpoint, or another run holds the workflow instance.
    /// </exception>
    /// <exception cref="InvalidDataException">
    /// The checkpoint does not fit the workflow, or the store can no longer read it.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The checkpoint store has no such
    /// checkpoint.</exception>
    /// <exception cref="WorkflowTurnFailedException">The workflow reported a failure.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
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

    // The turn's own failure stays primary over cancellation and disposal failures, and a
    // cancellation observed during disposal still prevents a successful return.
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
                // A cancellation callback of the workflow must not replace the turn failure.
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
                // Keep the turn failure primary if disposing the run also fails.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return events;
    }

    // MAF drops an input that the start executor cannot handle and ends the run without its start
    // event; RunStreamingAsync discards the answer. The message leaves out the accepted types,
    // because asking for them runs the executor factories again and disposes nothing they create.
    private static async Task<IReadOnlyList<WorkflowEvent>> DrainStart<TInput>(
        StreamingRun run,
        Workflow graph,
        TInput input,
        IWorkflowEventObserver? observer,
        CancellationToken cancellationToken
    )
    {
        var events = await Drain(run, observer, cancellationToken);
        if (events.OfType<WorkflowStartedEvent>().Any())
            return events;

        var start = graph.ReflectExecutors()[graph.StartExecutorId];
        throw new ArgumentException(
            $"The start executor '{start.Id}' ({start.ExecutorType}) does not accept an input of type {typeof(TInput)}.",
            nameof(input)
        );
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

    // A cancelled caller sees its own cancellation, even when the MAF run reports the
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
