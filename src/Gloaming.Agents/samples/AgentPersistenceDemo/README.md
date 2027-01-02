# Document editor

A console program that proposes a document, refines it after a review and accepts it, with everything rebuilt from the
database between the steps. It uses a Microsoft Agent Framework (MAF) workflow, all three
[agent packages](../../README.md) and a
[conversation transcript](../../../Gloaming.Conversations/Gloaming.Conversations.EntityFrameworkCore/README.md). The
model client is a [stand-in](RecordingClient.cs) that answers without a call, so running it costs nothing.

Run it from the repository root against an empty PostgreSQL database that you can throw away:

```bash
export GLOAMING_AGENT_TEST_CONNECTION_STRING='<disposable, empty PostgreSQL database>'
dotnet run --project src/Gloaming.Agents/samples/AgentPersistenceDemo/AgentPersistenceDemo.csproj
```

It ends with one line that starts with `PASS`. A second run needs an empty database again.

The [journey](AdoptionJourney.cs) registers the context, the save guard and the three stores. It has four steps, each
with a service scope and context of its own, and in one transaction:

1. Start the workflow, and store the first proposal.
2. Resume it with a correction. The agent still knows the first input, from its stored history.
3. Remove the old checkpoints and history snapshots, and keep what the current checkpoint needs.
4. Resume the workflow with an acceptance. This makes no model call.

A transaction commits all that its step stored together: the agent history, the checkpoints, the visible proposal and
the row with the current checkpoint. The stores save only their own rows, so the journey saves that last row itself. The
[editor](DocumentEditor.cs) runs a step: it injects the three services and opens the stores from them. The
[context](DemoContext.cs) maps all of the rows into the schema `documents`.

This is an example, not a deployment:

- `EnsureCreated` stands in for migrations and for the rights of a runtime login.
- A PostgreSQL advisory lock with one fixed key serializes the turns, because there is one document. In your application,
  choose the lock keys and decide what a second turn does while the first one runs.
- A transaction stays open while the model answers. To avoid that, run the two agent stores without a transaction, with a
  lock or a lease that outlives a save, and update the current checkpoint in a short transaction of its own
  ([what both stores share](../../README.md#what-both-stores-share)).
