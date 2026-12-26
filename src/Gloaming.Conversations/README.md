# Conversations family

What the users of an application see of a conversation, apart from what an agent works from.

| Package | Use it for |
| --- | --- |
| [Gloaming.Conversations.EntityFrameworkCore](Gloaming.Conversations.EntityFrameworkCore/README.md) | An ordered transcript in your own EF Core context, to which entries are only added. It references no agent framework, model client or workflow package. |

The [document editor](../Gloaming.Agents/samples/AgentPersistenceDemo/README.md) of the
[Agents family](../Gloaming.Agents/README.md) uses it beside the history and the checkpoints of an agent. The tests
are part of that family's suites; the [test guide](../../tests/README.md#maintained-suites) lists them.
