namespace Gloaming.Messaging.StorageBehaviour;

// The storage operations that the cancellation tests run, by the name a case carries. They issue their
// SQL in different ways.
public static class CancelledOperations
{
    public static TheoryData<string> All { get; } =
        new("enqueue", "receive", "dispatch", "process", "retention", "list", "redrive");
}
