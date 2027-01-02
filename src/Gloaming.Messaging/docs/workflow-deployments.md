# Workflow deployments

This guide is for releasing a module that has [workflows](workflows.md) in progress. A new release reads the
rows that the old one wrote: their input, state, pending request and stored outcomes. This is about releases
of your application. A new version of Gloaming is another matter: before 1.0 it isn't guaranteed to read
workflow rows that an earlier one stored ([pre-1.0
versions](../../../docs/compatibility.md#pre-10-versions)).

The `DefinitionVersion` is not the version of your application. A release can keep version 1 as long as it
can continue every stored workflow. **A definition with another version refuses the stored rows**, also to
read them; nothing migrates them or runs the start again.

## What a release must keep

Keeping the version is a promise that you make. The library can't tell that a meaning changed, that a
continuation was renamed or that a reply has a new version. With the last two, `ReadAsync` still works and
the reply fails when it arrives.

- **Names:** the workflow type, the definition version, and the name of every continuation that a stored
  workflow can still wait at. The name of the C# class doesn't matter.
- **State:** old JSON must still be read with the meaning it had. Give a new optional field a default that
  is valid for old rows. A new required field, a renumbered enum or a stricter check breaks old rows.
- **Input:** a repeated start compares its input with the stored JSON. A new field that serializes a default
  therefore makes an equal start fail, even when the state is still read.
- **Replies:** the message names, versions and checks of every reply that is still expected. A stored
  outcome is compared with the original reply, so don't upcast a reply before you pass it to the workflow.
  [Queued messages](schema-compatibility.md) have rules of their own.
- **Signals:** the bindings and the state that a pause still needs, however long it lasts.
- **Obligations:** what the old code has requested or accepted, compensation included.

## Roll out

1. **List what is stored:** the types and versions, the continuations that workflows wait at, those that
   await input, pending requests, and replies in the inbox. Completed rows count too while someone can read
   them, repeat their start or deliver a late reply. Take a backup.
2. **Run the new release against old rows**, in a restored or disposable database: waiting, paused,
   completed and refused workflows, with late and repeated replies. Reading alone isn't enough; run the
   continuations and signals. Test the way back as well.
3. **Stop the old workers, then start the new ones.** Old and new code side by side is safe only if each can
   read what the other writes. The outbox and inbox keep the waiting messages meanwhile.
4. **Watch the workflow states and the inbox failures.** When the release can't continue the workflows, stop
   it and put compatible code back. A refused reply is a failure of its delivery: it is retried, or waits as
   a dead letter for a [redrive](inbox-recovery.md#authorized-redrive-of-retained-work), and the workflow is
   unchanged.
5. **After a crash or a commit whose outcome you don't know,** read the progress. A repeated reply is
   recognized. A signal isn't, so decide from the progress whether to send it again.

Going back also needs a look at what the new release wrote. An old release that ignores an unknown field
drops it when it writes the state again, so such a field must not matter.

## When the release can't stay compatible

| Choice | When | What it asks of you |
| --- | --- | --- |
| Keep the old definition's promises in the new release | Workflows wait for long, on replies or people | The section above, for as long as the rows are kept |
| Drain first | Work is short, and new starts can pause | Stop starts, signals and their producers; keep the workers running until every active workflow, request and reply has settled; decide about paused workflows one by one. A missing reply is not a failure |
| Use a new workflow type | New work gets new rules | Keep the old type registered for its rows, and route starts yourself |
| Migrate the rows yourself | None of these works | Transform input, state, stored operations and replies, with your own locking, audit and way back |

A count of active workflows is not a safe gate for draining: it locks nothing, and sees neither the broker
nor the receiver. **After a drain the completed rows remain**, and a definition with a new version refuses
them too. Changing the version with SQL, or deleting the rows, loses the protection against repeated starts
and late replies. [Retention](workflows.md#retention) deletes completed rows by age, and says what a late
repeat does afterwards and how long to keep them.

The [workflow deployment fixture](../tests/Fixtures/WorkflowDeployment/README.md) is a small application
whose commands continue one stored workflow, with switches for three incompatible releases.
