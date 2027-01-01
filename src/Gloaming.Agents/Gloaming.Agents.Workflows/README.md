# Gloaming.Agents.Workflows

Starts or resumes a Microsoft Agent Framework (MAF) workflow in process, runs one turn of it, and returns the turn's
events.

## When to use it

- A web request or a job runs a workflow until it ends or waits for an answer, and must learn of every failure.
- You want to answer one pending request of a stored checkpoint, checked by its ID and its types.

A turn runs only inside the call that started it. This is no scheduler and no durable host.

## Install

```bash
dotnet add package Gloaming.Agents.Workflows
```

It brings MAF's workflows ([version](../../../docs/compatibility.md#dependency-baseline)) and
[`Gloaming.AdoNet`](../../Gloaming.AdoNet/README.md), and no EF Core. To keep checkpoints in your database, add the
[EF Core store](../Gloaming.Agents.Workflows.EntityFrameworkCore/README.md); every other
`ICheckpointStore<JsonElement>` works too.

## Example

```csharp
// store is any ICheckpointStore<JsonElement>.
var events = await NativeWorkflowExecution.StartAsync(
    graph, new DraftInput("Annual report"), store, cancellationToken: cancellationToken);

// Null when the turn raised no ReviewRequest. Store the three IDs in a row of your own:
if (events.PendingRequest<ReviewRequest>() is { } pending)
{
    conversation.RequestId = pending.RequestId;
    conversation.SessionId = pending.Checkpoint.SessionId;
    conversation.CheckpointId = pending.Checkpoint.CheckpointId;
    Show(pending.Data.Proposal);
}

// Later, perhaps in another process, with a new graph and a new store:
var continued = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
    graph, new CheckpointInfo(conversation.SessionId, conversation.CheckpointId), store,
    conversation.RequestId, new ReviewResponse(true), cancellationToken: cancellationToken);

// Null when the turn yielded no ReviewOutcome, for example because it waits again:
var outcome = continued.Output<ReviewOutcome>();
```

For a turn that nobody has to resume, leave the checkpoints out. A request that is still pending at its end is then
neither answered nor kept:

```csharp
var events = await NativeWorkflowExecution.StartWithoutCheckpointsAsync(
    graph, new DraftInput("Annual report"), cancellationToken: cancellationToken);
```

## Guides

- [Document editor](../samples/AgentPersistenceDemo/README.md): start, resume with a correction, resume with an
  acceptance, each from stored state.
- [Workflow evaluations](../../Gloaming.Evaluations/samples/WorkflowEvaluationDemo/README.md): turns without
  checkpoints.
- [Read a pending request](#read-a-pending-request) and [read the output](#read-the-output).
- [When a turn fails](#when-a-turn-fails) and [serializer options of checkpoints](#serializer-options-of-checkpoints).

## Start and resume

- **A start refuses an input that the workflow doesn't accept:** it throws `ArgumentException` before a handler runs or
  a checkpoint is saved. What the workflow starts with decides what it accepts:

  | The workflow starts with | It accepts |
  | --- | --- |
  | An executor or an agent | An input whose declared type `TInput` it handles, because MAF goes by that and not by the runtime type. Don't declare the input as `object` |
  | A request port | An input whose runtime type is the request type of the port or derived from it, and an `ExternalRequest`. MAF looks into that one later, and the turn fails with `WorkflowTurnFailedException` when its data doesn't fit the port |
  | A sub-workflow | An input whose runtime type the start of the sub-workflow names and handles: an executor instance, a function, an agent or a port. A port bound with `allowWrappedRequests: false` names only its own request type here, so it takes an `ExternalRequest` only when that type covers it |
  | A sub-workflow that starts with another sub-workflow, or with an executor that has a handler for every type (`AddCatchAll`) and names no type that fits | None, because MAF passes none on to it. Let the sub-workflow start with an executor that handles your type and sends it on |

- **Some inputs of a request port or a sub-workflow aren't checked.** MAF can drop one that nothing handles, and the
  turn then returns its events as if it had succeeded:
  - a `PortableValue`, because looking into it can change it, and an `ExternalResponse`, which MAF treats as the answer
    to a request;
  - every input of a sub-workflow that starts with an executor from a factory (`BindExecutor` on a function that creates
    it), because only a further run of the factory would tell the types;
  - every input where the binding of the port, of the sub-workflow or of the start in it has a factory of your own, or
    where a copied `SubworkflowBinding` names another workflow than its original;
  - an input that the executor instance in a sub-workflow can handle but doesn't name, when it overrides
    `InitializeAsync`, because it can name the type there. An executor with `AddCatchAll` can handle every type.
- **Don't copy only the factory of another binding** into that of a sub-workflow or a function (`with { FactoryAsync = … }`).
  The check goes by the workflow or the input type that the copy names, and can refuse an input that the other factory's
  executor would handle.
- **After a refusal by a request port or a sub-workflow you can start the same graph.** After one by a start executor,
  as after any other start, a graph that holds an executor instance can't be started again, unless the executor
  implements `IResettableExecutor` or is declared shareable between runs. Build the graph anew for each turn.
- **A refusal can have configured an executor instance:** MAF calls its `ConfigureProtocol` once and keeps the result,
  so the routes must not depend on something that you change later.
- **A resume answers one request:** the pending one with this ID and with exactly the types `TRequest` and `TResponse`.
  MAF alone would read stored JSON into an unrelated type of the same shape. When no pending request fits, the
  resume throws `InvalidOperationException`. Other requests stay pending.
- **A turn ends when the workflow ends, waits for an answer or is halted by an executor.** In a turn with checkpoints,
  each superstep that completes stores one. A halt ends the turn before its superstep completes, so the events name no
  checkpoint of that superstep. A request event alone doesn't show that a checkpoint was stored.
- **A start returns all events of its turn, a resume only those after the answer.** An `IWorkflowEventObserver` sees each
  event when it is read, for a resume also those of the restoration. It runs synchronously and must not block for
  long. An exception from it aborts the turn and reaches you unchanged.

You decide who may run the workflow, which checkpoint is resumed, and whether a graph still fits a checkpoint that an
earlier version of it wrote.

## Read a pending request

`PendingRequest<TRequest>()` reads the events of a turn and returns what `ResumeAsync` needs, with the typed data.

| The turn raised | Result |
| --- | --- |
| One request of this type, and its last superstep completed with a checkpoint | The request ID, that checkpoint and the data |
| No request, or only requests of other types | `null` |
| Several requests of this type | `InvalidOperationException` with their number |
| One request, but its last superstep didn't complete with a checkpoint | `InvalidOperationException` |

- **A request matches as in `ResumeAsync`:** its port declares exactly `TRequest`. Only the resume checks the type of the
  answer.
- **After a halt the method throws,** because the events name no checkpoint of the superstep in which an executor
  called `RequestHaltAsync`. MAF may still write one, which the events don't show.
  - If the halted superstep raised the request, no checkpoint that the events name holds it: the last
    `SuperStepCompletedEvent` has the checkpoint before it, from which the request can't be answered.
  - If a later superstep halted, the checkpoints that the events name from the request's superstep on hold the request,
    but not what happened in the halted superstep. Whether to resume from one of those is yours to decide.
- **A request of a sub-workflow needs a port in the outer workflow,** with an edge from the sub-workflow to the port
  and one back. Without it the events hold no request and the method returns `null`, although the request stays
  pending inside the sub-workflow, as `CompletionInfo.HasPendingRequests` of the last superstep shows.
- **Two kinds of request in one turn** are read with one call for each type. Several of one type you read from the
  `RequestInfoEvent`s, where each `Request` has its `RequestId`.
- **A request that an earlier turn raised isn't in the events of a resume,** also when it is still pending. Keep the ID
  of every request when it is raised. After each resume, use the newest checkpoint for all that are still unanswered,
  because an older one doesn't know the answers given since:

  ```csharp
  if (events.OfType<SuperStepEvent>().LastOrDefault()
      is SuperStepCompletedEvent { CompletionInfo: { HasPendingRequests: true, Checkpoint: { } newest } })
  {
      // Something is still pending. Store newest.SessionId and newest.CheckpointId.
  }
  ```

## Read the output

`Output<TOutput>()` returns the one output of a turn whose data is a `TOutput`, and `null` when there is none. For a
value type the result is nullable, so `Output<int>()` returns an `int?` that tells no output from the output `0`;
`Output<int?>()` doesn't compile. The type of the data decides and not that of the event, because the response of an
agent is a `WorkflowOutputEvent` too.

Several outputs of the type throw `InvalidOperationException` with their number. Where you expect several, read the
events:

```csharp
var outcomes = events.OfType<WorkflowOutputEvent>().Select(x => x.Data).OfType<ReviewOutcome>();
```

## When a turn fails

A failure that the workflow reports, of itself or of an executor, throws `WorkflowTurnFailedException`. `InnerException`
is the reported exception, or null when there was none, and `ExecutorId` names the executor when one failed. MAF
reports a checkpoint that the store couldn't write in the same way, with one exception.

**A failed write in the superstep in which an executor halts the workflow is not reported.** The events of the turn end
at the halt, so the turn returns them whatever the store threw. They end in the same way when the write succeeded, so
they don't show whether that checkpoint was stored.

```csharp
try
{
    events = await NativeWorkflowExecution.StartAsync(
        graph, input, store, cancellationToken: cancellationToken);
}
catch (WorkflowTurnFailedException failure)
    when (failure.InnerException?.GetBaseException() is QuotaExceededException)
{
    // Your model client's own exception.
}
```

- **Every other exception keeps its type,** such as one from restoring a checkpoint, from choosing the request or from
  the observer. Only your cancellation, as the next point says, takes the place of some of them.
- **A turn that your cancellation stops throws `OperationCanceledException` with your token.** For a
  turn with checkpoints, what an executor, a tool or the checkpoint store threw after you cancelled
  can be the inner exception:

  | They threw | `InnerException` of your cancellation |
  | --- | --- |
  | A cancellation of another token | That cancellation |
  | An exception with a `DbException` in its chain, reported by the workflow | A `WorkflowTurnFailedException` with the `ExecutorId`, and the exception inside it |
  | The same, from restoring the checkpoint | That exception |
  | Anything else | None: you get the failure itself, as without a cancellation |

  An exception of the observer or of the disposal is never translated.
- **A turn without checkpoints stores nothing,** so only the first row holds for it. An executor's
  `DbException` stays in a `WorkflowTurnFailedException`, also after you cancelled.
- **Without your cancellation,** one that an executor throws by itself, such as a timeout of a model
  client, is a failure of the workflow.
- **The same holds for the checkpoint store.** When it ends a write with a cancellation that isn't yours, such as a
  timeout of its own or the cancellation of another token, the turn fails, except after a halt. `InnerException` is the
  store's exception and `ExecutorId` is null. An `IWorkflowEventObserver` gets a `WorkflowErrorEvent` whose exception
  has the store's as its inner one.
- **After a failure or a cancellation, MAF is asked to cancel the run, and its disposal is awaited.** An executor or a
  tool that ignores its cancellation token delays the return.
- **The first failure counts.** A failure while cancelling or disposing doesn't replace it. When the turn itself went
  well, a failure of the disposal fails the turn, and so does your cancellation during it.

Nothing is retried. What a tool or a model did before the failure or the cancellation is not undone,
a checkpoint can have been stored, and your own transaction is yours to roll back. The cancellation
can also stand for a database error that only arrived after it, so read the inner exception before
you run the turn again.

## Serializer options of checkpoints

`StartAsync` and `ResumeAsync` take the store and create MAF's JSON checkpoint manager over it. Their optional
`serializerOptions` are passed to MAF, which writes with options of its own: camelCase names, names read in any case, no
null values, and numbers also read from strings.

- **They usually cover your types too:** messages, requests, responses and the state of executors. The names in a
  stored checkpoint then stay camelCase, whatever naming policy you pass.
- **Your options apply to types that MAF's can't resolve,** as in an application that turns reflection-based
  serialization off. There a changed naming policy or converter changes the stored form.
- **`AllowOutOfOrderMetadataProperties` is taken from your options.** Without it, MAF refuses a checkpoint whose
  `$type` property is no longer first, for example because a store changed the order.
- **Without options of your own,** the methods pass `JsonSerializerDefaults.Web` with reflection and with
  out-of-order metadata allowed.
- **Metadata for your own types is yours to supply** where reflection is off, and so is making an application work that
  is compiled ahead of time (AOT).

Pass the same options to a start and to each resume, or options that fit those the checkpoint was written with. What else a stored checkpoint depends on is
in [compatibility](../../../docs/compatibility.md#four-separate-obligations).
