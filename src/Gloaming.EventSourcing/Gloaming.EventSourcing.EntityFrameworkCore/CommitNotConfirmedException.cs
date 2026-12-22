namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>
/// An operation that owns its transaction began the commit and got no acknowledgment, so its
/// writes may or may not be durable.
/// </summary>
/// <remarks>
/// Read the current state in a fresh context before deciding to repeat the operation. The
/// <see cref="Exception.InnerException"/> is what the commit threw; it is an
/// <see cref="OperationCanceledException"/> when cancellation interrupted the commit.
/// </remarks>
public sealed class CommitNotConfirmedException : Exception
{
    /// <summary>Reports a commit that began and was not acknowledged.</summary>
    /// <param name="commitFailure">The exception the commit threw.</param>
    public CommitNotConfirmedException(Exception commitFailure)
        : base("The commit was not confirmed; its writes may be durable.", commitFailure) { }
}
