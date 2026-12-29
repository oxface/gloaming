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
var checkpoints = NativeWorkflowExecution.Checkpoints(store);
var events = await NativeWorkflowExecution.StartAsync(
    graph, new DraftInput("Annual report"), checkpoints, cancellationToken: cancellationToken);

// Later, with a new graph and a new store. You kept the checkpoint and the request ID:
var continued = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
    graph, checkpoint, checkpoints, requestId, new ReviewResponse(true),
    cancellationToken: cancellationToken);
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
- [When a turn fails](#when-a-turn-fails) and [serializer options of checkpoints](#serializer-options-of-checkpoints).

## Start and resume

- **A start passes on the declared type of the input,** because MAF decides by `TInput` and not by the runtime type
  whether the workflow accepts it. Don't declare it as `object`. An input that the workflow doesn't accept throws
  `ArgumentException` before a handler runs or a checkpoint is saved. A workflow that starts with a request port or a
  sub-workflow takes every type, so nothing is refused there.
- **A graph that holds an executor instance can't be started again,** also after such a refusal, unless the executor
  implements `IResettableExecutor` or is declared shareable between runs. Build the graph anew for each turn.
- **A resume answers one request:** the pending one with this ID and with exactly the types `TRequest` and `TResponse`.
  MAF alone would read stored JSON into an unrelated type of the same shape. When no pending request fits, the
  resume throws `InvalidOperationException`. Other requests stay pending.
- **A turn ends when the workflow ends or waits for an answer,** and its last checkpoint is complete. The first
  request event alone doesn't show that a checkpoint was stored.
- **A start returns all events of its turn, a resume only those after the answer.** An `IWorkflowEventObserver` sees each
  event when it is read, for a resume also those of the restoration. It runs synchronously and must not block for
  long. An exception from it aborts the turn and reaches you unchanged.

You decide who may run the workflow, which checkpoint is resumed, and whether a graph still fits a checkpoint that an
earlier version of it wrote.

## When a turn fails

A failure that the workflow reports, of itself or of an executor, throws `WorkflowTurnFailedException`. `InnerException`
is the reported exception, or null when there was none, and `ExecutorId` names the executor when one failed. MAF
reports a checkpoint that the store couldn't write in the same way.

```csharp
try
{
    events = await NativeWorkflowExecution.StartAsync(
        graph, input, checkpoints, cancellationToken: cancellationToken);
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
- **After a failure or a cancellation, MAF is asked to cancel the run, and its disposal is awaited.** An executor or a
  tool that ignores its cancellation token delays the return.
- **The first failure counts.** A failure while cancelling or disposing doesn't replace it. When the turn itself went
  well, a failure of the disposal fails the turn, and so does your cancellation during it.

Nothing is retried. What a tool or a model did before the failure or the cancellation is not undone,
a checkpoint can have been stored, and your own transaction is yours to roll back. The cancellation
can also stand for a database error that only arrived after it, so read the inner exception before
you run the turn again.

## Serializer options of checkpoints

`Checkpoints(store, serializerOptions)` creates MAF's JSON checkpoint manager. MAF writes with options of its own:
camelCase names, names read in any case, no null values, and numbers also read from strings.

- **They usually cover your types too:** messages, requests, responses and the state of executors. The names in a
  stored checkpoint then stay camelCase, whatever naming policy you pass.
- **Your options apply to types that MAF's can't resolve,** as in an application that turns reflection-based
  serialization off. There a changed naming policy or converter changes the stored form.
- **`AllowOutOfOrderMetadataProperties` is taken from your options.** Without it, MAF refuses a checkpoint whose
  `$type` property is no longer first, for example because a store changed the order.
- **Without options of your own,** the method passes `JsonSerializerDefaults.Web` with reflection and with
  out-of-order metadata allowed.
- **Metadata for your own types is yours to supply** where reflection is off, and so is making an application work that
  is compiled ahead of time (AOT).

Read stored checkpoints with options that fit those they were written with. What else a stored checkpoint depends on is
in [compatibility](../../../docs/compatibility.md#four-separate-obligations).
