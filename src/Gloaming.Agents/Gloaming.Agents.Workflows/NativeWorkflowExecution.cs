using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gloaming.AdoNet.StorageAuthoring;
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

    /// <summary>
    /// Starts a workflow with checkpoints and returns its events once it has a pending request or
    /// ends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A failure the workflow reports throws <see cref="WorkflowTurnFailedException"/>, and so does a
    /// checkpoint that the store could not write, also when the store ended the write with an
    /// <see cref="OperationCanceledException"/> that is not the caller's. A failed write in the
    /// superstep in which an executor halts the workflow is not reported: the turn returns its
    /// events. After the caller cancelled, a reported <see cref="OperationCanceledException"/>, or a
    /// reported failure that has a <see cref="System.Data.Common.DbException"/> in its chain,
    /// throws the caller's cancellation instead. Its inner exception is the reported cancellation itself, or a
    /// <see cref="WorkflowTurnFailedException"/> that holds the reported failure and the executor's
    /// ID. The same two kinds of failure while a checkpoint is restored are the inner exception
    /// directly. Every other exception keeps its type, and so does everything that the observer or
    /// the disposal throws.
    /// </para>
    /// <para>
    /// The caller's cancellation does not say why the turn failed or that nothing happened: an
    /// unrelated database error that arrives after the cancellation is reported the same way, and
    /// tools, models and checkpoints can have taken effect. Read the inner exception before running
    /// the turn again.
    /// </para>
    /// <para>
    /// A failed or cancelled turn asks MAF to cancel the run. Disposal is awaited and can be
    /// delayed by executors that do not cooperate. A turn failure takes precedence over failures
    /// when requesting cancellation or disposing the run. After the events were read and the run
    /// disposed, caller cancellation is checked before returning events.
    /// </para>
    /// <para>
    /// An input that the workflow does not accept is refused before a handler runs or a checkpoint is
    /// saved. For a start executor, MAF decides by <typeparamref name="TInput"/> and not by the
    /// runtime type. For a request port or a sub-workflow at the start the runtime type decides: the
    /// input must be a request of that port, or the start of the sub-workflow must name and handle
    /// its type. MAF passes nothing on to a sub-workflow that starts with another sub-workflow, or
    /// with an executor that has a handler for every type and names no type that fits, so an input
    /// is refused there.
    /// </para>
    /// <para>
    /// A request port also takes an <see cref="ExternalRequest"/>, and MAF fails the turn when what
    /// is in it does not fit the port.
    /// </para>
    /// <para>
    /// Some inputs of a request port or a sub-workflow are not checked: a <see cref="PortableValue"/>,
    /// an <see cref="ExternalResponse"/>, and every input where the binding of the port, of the
    /// sub-workflow or of the start in it has a factory of the application, or where a copied
    /// <see cref="SubworkflowBinding"/> names another workflow than its original. Nor is one checked
    /// that the executor instance in a sub-workflow can handle but does not name, when it overrides
    /// <see cref="Executor.InitializeAsync(IWorkflowContext, CancellationToken)"/>, because it can
    /// name the type there. MAF can drop such an input, and the turn then returns its events.
    /// </para>
    /// <para>
    /// The binding of a sub-workflow or of a function that was copied with only the factory of
    /// another one contradicts itself: the check goes by the workflow or the input type that the
    /// copy names, and can refuse an input that the other factory's executor would handle.
    /// </para>
    /// <para>
    /// After a refusal by a request port or a sub-workflow, the graph can be started. After a start
    /// executor refused the input, as after any other start, a graph that holds an executor instance
    /// without <see cref="IResettableExecutor"/> cannot be started again, unless the instance is
    /// declared shareable across runs: build the graph anew. Either refusal can have called
    /// <see cref="Executor.ConfigureProtocol(ProtocolBuilder)"/> of the executor instance that
    /// decides, and the instance keeps the result.
    /// </para>
    /// <para>
    /// The serializer options are passed to MAF as its custom serializer options. MAF decides which
    /// values they serialize, so they need not change the stored property names. See the
    /// <see href="https://learn.microsoft.com/agent-framework/workflows/checkpoints">MAF checkpoint
    /// documentation</see>
    /// and this package's README. Allow out-of-order metadata in options you pass: a checkpoint
    /// whose <c>$type</c> property a store has moved from first place is otherwise refused. Resume
    /// with options compatible with those that wrote the checkpoint.
    /// </para>
    /// </remarks>
    /// <typeparam name="TInput">
    /// The declared type of the input. A start executor must handle this type, a base class or an
    /// interface of it, unless it takes every type.
    /// </typeparam>
    /// <param name="graph">The workflow to run.</param>
    /// <param name="input">The workflow's input.</param>
    /// <param name="store">Keeps the checkpoints of the run.</param>
    /// <param name="observer">Optionally receives each event as it is read.</param>
    /// <param name="serializerOptions">
    /// MAF's custom serializer options for the checkpoints, or <see langword="null"/> for
    /// <see cref="JsonSerializerDefaults.Web"/> with <see cref="DefaultJsonTypeInfoResolver"/>
    /// metadata and out-of-order metadata allowed.
    /// </param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <returns>The turn's events, in order.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="graph"/>, <paramref name="input"/> or <paramref name="store"/> is
    /// null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The workflow does not accept the input.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another run holds the workflow
    /// instance.</exception>
    /// <exception cref="WorkflowTurnFailedException">The workflow reported a failure, or
    /// that the store could not write a checkpoint.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the turn
    /// returned its events. The remarks describe the inner exception, if there is one.</exception>
    public static async Task<IReadOnlyList<WorkflowEvent>> StartAsync<TInput>(
        Workflow graph,
        TInput input,
        ICheckpointStore<JsonElement> store,
        IWorkflowEventObserver? observer = null,
        JsonSerializerOptions? serializerOptions = null,
        CancellationToken cancellationToken = default
    )
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(store);
        cancellationToken.ThrowIfCancellationRequested();
        await WorkflowStartInput.ThrowIfDroppedAsync(graph, input);

        return await Turn(
            token =>
                InProcessExecution.RunStreamingAsync(
                    graph,
                    input,
                    Checkpoints(store, serializerOptions),
                    cancellationToken: token
                ),
            (run, token) => DrainStart(run, graph, input, observer, stored: true, token),
            stored: true,
            cancellationToken
        );
    }

    /// <summary>
    /// Starts a workflow without checkpoints and returns its events once it has a pending request
    /// or ends.
    /// </summary>
    /// <remarks>
    /// Pending requests are neither answered nor saved. The turn stores nothing, so a reported
    /// failure throws <see cref="WorkflowTurnFailedException"/> also after the caller cancelled,
    /// with a <see cref="System.Data.Common.DbException"/> in its chain or not. Only a reported
    /// <see cref="OperationCanceledException"/> throws the caller's cancellation then, with the
    /// reported one inside. Disposal, the refusal of an input and starting the same graph again
    /// follow the same rule as in <see cref="StartAsync{TInput}"/>.
    /// </remarks>
    /// <typeparam name="TInput">
    /// The declared type of the input. A start executor must handle this type, a base class or an
    /// interface of it, unless it takes every type.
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
    /// The workflow does not accept the input.
    /// </exception>
    /// <exception cref="InvalidOperationException">Another run holds the workflow
    /// instance.</exception>
    /// <exception cref="WorkflowTurnFailedException">The workflow reported a failure.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the turn
    /// returned its events. The remarks describe the inner exception, if there is one.</exception>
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
        await WorkflowStartInput.ThrowIfDroppedAsync(graph, input);

        return await Turn(
            token => InProcessExecution.RunStreamingAsync(graph, input, cancellationToken: token),
            (run, token) => DrainStart(run, graph, input, observer, stored: false, token),
            stored: false,
            cancellationToken
        );
    }

    /// <summary>
    /// Restores a checkpoint, answers its pending request and returns the events that follow.
    /// </summary>
    /// <remarks>
    /// Only a pending request with this ID and with exactly these request and response types is
    /// answered. The returned events leave out those of the restoration. Failure, cancellation,
    /// disposal and the serializer options follow the same rule as <see cref="StartAsync{TInput}"/>.
    /// </remarks>
    /// <typeparam name="TRequest">The data type of the pending request.</typeparam>
    /// <typeparam name="TResponse">The type of the answer that the request expects.</typeparam>
    /// <param name="graph">The workflow that wrote the checkpoint.</param>
    /// <param name="head">The checkpoint to resume from, which the caller chose.</param>
    /// <param name="store">Has the checkpoint and keeps the following ones.</param>
    /// <param name="requestId">The ID of the pending request.</param>
    /// <param name="response">The answer to the request.</param>
    /// <param name="observer">Optionally receives each event as it is read.</param>
    /// <param name="serializerOptions">
    /// MAF's custom serializer options for the checkpoints, compatible with those that wrote
    /// <paramref name="head"/>, or <see langword="null"/> for the default of
    /// <see cref="StartAsync{TInput}"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <returns>The events after the answer, in order.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="graph"/>, <paramref name="head"/>, <paramref name="store"/> or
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
    /// <exception cref="WorkflowTurnFailedException">The workflow reported a failure, or
    /// that the store could not write a checkpoint.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the turn
    /// returned its events. The remarks of <see cref="StartAsync{TInput}"/> describe the inner
    /// exception, if there is one.</exception>
    public static async Task<IReadOnlyList<WorkflowEvent>> ResumeAsync<TRequest, TResponse>(
        Workflow graph,
        CheckpointInfo head,
        ICheckpointStore<JsonElement> store,
        string requestId,
        TResponse response,
        IWorkflowEventObserver? observer = null,
        JsonSerializerOptions? serializerOptions = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        cancellationToken.ThrowIfCancellationRequested();

        return await Turn(
            token =>
                InProcessExecution.ResumeStreamingAsync(
                    graph,
                    head,
                    Checkpoints(store, serializerOptions),
                    cancellationToken: token
                ),
            Continue,
            stored: true,
            cancellationToken
        );

        async Task<IReadOnlyList<WorkflowEvent>> Continue(StreamingRun run, CancellationToken token)
        {
            var waiting = await Drain(run, observer, stored: true, token);
            var request = waiting
                .OfType<RequestInfoEvent>()
                .Select(x => x.Request)
                .SingleOrDefault(x =>
                    x.RequestId == requestId
                    && x.PortInfo.ResponseType.IsMatch<TResponse>()
                    && WorkflowEventListExtensions.IsRequestOf<TRequest>(x)
                )
                ?? throw new InvalidOperationException(
                    "The selected typed request is not pending at this checkpoint."
                );
            await run.SendResponseAsync(request.CreateResponse(response));
            return await Drain(run, observer, stored: true, token);
        }
    }

    private static CheckpointManager Checkpoints(
        ICheckpointStore<JsonElement> store,
        JsonSerializerOptions? serializerOptions
    ) =>
        CheckpointManager.CreateJson(
            new TurnCheckpointStore(store),
            serializerOptions ?? DefaultSerializerOptions
        );

    // The turn's own failure stays primary over cancellation and disposal failures, and a
    // cancellation observed during disposal still prevents a successful return.
    private static async Task<IReadOnlyList<WorkflowEvent>> Turn(
        Func<CancellationToken, ValueTask<StreamingRun>> start,
        Func<StreamingRun, CancellationToken, Task<IReadOnlyList<WorkflowEvent>>> body,
        bool stored,
        CancellationToken cancellationToken
    )
    {
        // A restore reads the checkpoint store.
        var run = await TranslateAsync(BeginAsync(), stored, cancellationToken);
        IReadOnlyList<WorkflowEvent> events;
        bool failed = false;
        try
        {
            events = await body(run, cancellationToken);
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

        async Task<StreamingRun> BeginAsync() => await start(cancellationToken);
    }

    // MAF drops an input that the start executor cannot handle and ends the run without its start
    // event; RunStreamingAsync discards the answer. The message leaves out the accepted types,
    // because asking for them runs the executor factories again and disposes nothing they create.
    private static async Task<IReadOnlyList<WorkflowEvent>> DrainStart<TInput>(
        StreamingRun run,
        Workflow graph,
        TInput input,
        IWorkflowEventObserver? observer,
        bool stored,
        CancellationToken cancellationToken
    )
    {
        var events = await Drain(run, observer, stored, cancellationToken);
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
        bool stored,
        CancellationToken cancellationToken
    )
    {
        var events = new List<WorkflowEvent>();
        await using var stream = run.WatchStreamAsync(
                blockOnPendingRequest: false,
                cancellationToken
            )
            .GetAsyncEnumerator(cancellationToken);
        while (await TranslateAsync(MoveNextAsync(), stored, cancellationToken))
        {
            // The observer gets no token, so what it throws stays outside the translation.
            observer?.OnEvent(stream.Current);
            await ThrowIfFailedAsync(stream.Current, stored, cancellationToken);

            events.Add(stream.Current);
        }

        cancellationToken.ThrowIfCancellationRequested();

        return events;

        async Task<bool> MoveNextAsync() => await stream.MoveNextAsync();
    }

    // A turn with checkpoints reads or writes their store, and its executors run as part of that
    // work. A turn without them does no database work, so what its executors throw stays what it
    // is.
    private static Task<T> TranslateAsync<T>(
        Task<T> work,
        bool stored,
        CancellationToken cancellationToken
    ) => stored ? DatabaseCancellation.AwaitAndTranslateAsync(work, cancellationToken) : work;

    // MAF reports what an executor, a tool or a write of the checkpoint store threw as an event.
    private static Task ThrowIfFailedAsync(
        WorkflowEvent item,
        bool stored,
        CancellationToken cancellationToken
    )
    {
        var failure = item switch
        {
            WorkflowErrorEvent error => Failed(null, error.Exception, cancellationToken),
            ExecutorFailedEvent failed => Failed(failed.ExecutorId, failed.Data, cancellationToken),
            _ => null,
        };
        return failure is null
            ? Task.CompletedTask
            : TranslateAsync(Task.FromException<bool>(failure), stored, cancellationToken);
    }

    // A cancelled caller sees its own cancellation, even when the MAF run reports the
    // cancellation as a failure; every other reported failure is wrapped.
    private static Exception Failed(
        string? executorId,
        Exception? native,
        CancellationToken cancellationToken
    )
    {
        // The store's own exception decides, not the one that brought it through MAF.
        var reported = native is CheckpointWriteCancelledException write
            ? write.Cancellation
            : native;
        return reported is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? new OperationCanceledException(
                "The caller cancelled the operation.",
                reported,
                cancellationToken
            )
            : new WorkflowTurnFailedException(executorId, reported);
    }
}
