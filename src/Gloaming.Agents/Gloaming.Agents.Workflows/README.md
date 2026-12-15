# Native workflow turns

Thin helpers over MAF Workflows, with no EF dependency. For checkpointed turns, use an
independent native checkpoint store or the separately selected [EF store](../Gloaming.Agents.Workflows.EntityFrameworkCore/README.md).

```csharp
var checkpoints = NativeWorkflowExecution.Checkpoints(store);
var events = await NativeWorkflowExecution.StartAsync(
    graph, typedInput, checkpoints, observe: Observe, cancellationToken: token);
// Reconstruct the consumer's graph and store before a subsequent operation:
var continued = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
    graph, selectedCheckpoint, checkpoints, selectedRequestId, response,
    observe: Observe, cancellationToken: token);
```

The [evaluation example](../../Gloaming.Evaluations/samples/WorkflowEvaluationDemo/README.md)
uses the same event drain without a checkpoint store:

```csharp
var events = await NativeWorkflowExecution.StartWithoutCheckpointsAsync(
    graph, typedInput, observe: Observe, cancellationToken: token);
```

Use this entry point for a single turn. It does not answer pending requests or retain
checkpoints for resumption.

All three entry points apply one failure rule. A turn failure takes precedence over failures in
native cancellation or disposal. A disposal failure after a successful turn still fails the turn.
Caller cancellation during disposal prevents a successful return, but cleanup is still awaited.

Start preserves the declared generic input type; avoid erasing it to `object`. Resume requires
the selected native request ID and exact declared request/response types. It checks native
port type identities because restored JSON can be structurally deserializable into unrelated
CLR request types. Other pending requests remain native requests with their original correlation.
No custom human-input protocol or business checkpoint/head selection is introduced.

The observer sees native restoration and continuation events. Start returns its turn's events;
resume returns continuation events after answering, excluding the initial restoration events.
Each turn drains through the native pending-request halt, including checkpoint completion;
the first request event alone is insufficient evidence of a retained checkpoint. Observers run
synchronously and must not block indefinitely. Their exceptions abort the turn.

Native workflow/executor exceptions are propagated after observation; a native workflow failure
without an exception produces a payload-free InvalidOperationException. Cancellation aborts
the turn and requests native run cancellation; stopping event enumeration alone does not stop
native work. Runs are asynchronously disposed. No failure becomes a successful business result.
Caller rollback/context disposal, cancellation cooperation of tools, uncertain effects and
recovery decisions remain explicit. No automatic retries or external-effect compensation occur.

`Checkpoints` constructs MAF's JSON checkpoint manager. At the
[pinned MAF version](../../../docs/compatibility.md#dependency-baseline), MAF writes checkpoints
with its own serializer options: camelCase property names, case-insensitive property matching, null
values omitted and numbers readable from strings. Unless the application disables reflection by
default, these options also resolve consumer messages, request/response payloads and executor
state, so stored property names stay camelCase whatever options the caller passes. MAF uses the
caller's options only for types its own options cannot resolve, and applies their
`AllowOutOfOrderMetadataProperties` value to its own reader. Without caller options,
`Checkpoints` passes `JsonSerializerDefaults.Web` with default reflection metadata and
out-of-order metadata allowed.

Restore retained checkpoints with options compatible with those that wrote them. Without
out-of-order metadata, MAF rejects a checkpoint whose `$type` property is no longer first. For
types the caller's options serialize, a different naming policy or converter changes the stored
form. Consumers own custom type metadata, graph identity/version compatibility and any AOT
requirements. This is bounded in-process execution, not a scheduler or durable host. See the
[reconstructing consumer](../samples/AgentPersistenceDemo/README.md).
