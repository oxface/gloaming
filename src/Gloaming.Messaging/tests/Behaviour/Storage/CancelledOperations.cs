namespace Gloaming.Messaging.StorageBehaviour;

// The storage operations that the cancellation tests run, by the name a case carries. They issue their
// SQL in different ways.
public static class CancelledOperations
{
    public static IReadOnlyList<string> Names { get; } =
    ["enqueue", "receive", "dispatch", "dispatch batch", "process", "retention", "list", "redrive"];

    public static TheoryData<string> All { get; } = [.. Names];
}
