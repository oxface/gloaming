namespace Gloaming.Messaging.StorageBehaviour;

// The storage and scheduling operations that CancelledStatementBehaviour runs, by the name a case
// carries.
public static class CancelledStatementOperations
{
    public static TheoryData<string> All { get; } =
        new(
            "enqueue",
            "dispatch",
            "list outbox",
            "get outbox",
            "redrive outbox",
            "discard outbox",
            "backlog",
            "inbox backlog",
            "due-intent backlog",
            "delete completed",
            "receive",
            "receive again",
            "process",
            "list inbox",
            "get inbox",
            "redrive inbox",
            "discard inbox",
            "delete processed",
            "stage",
            "suppress",
            "suppress pending",
            "release",
            "delete closed",
            "register set",
            "complete set",
            "time out set",
            "register recurrence",
            "plan recurrence",
            "stop recurrence"
        );
}
