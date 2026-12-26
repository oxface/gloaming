namespace Gloaming.ContextCompositionTests;

// What the handler throws after its writes, if anything, and what the processor reported.
internal sealed class NoteHandling(Exception? failure)
{
    internal Exception? Failure { get; } = failure;
    internal List<Exception> Failures { get; } = [];

    // Thrown by the next delivery only, while its note is staged and not yet saved.
    internal Exception? NextUnsavedFailure { get; set; }
}
