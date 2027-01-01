namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>
/// An operation that owns its transaction began the commit and got no acknowledgment, so its
/// writes may or may not be durable.
/// </summary>
/// <remarks>
/// Read the current state in a fresh context before deciding to repeat the operation. It doesn't
/// repeat itself, also when the context has an execution strategy that retries. The properties name
/// what the operation wrote: <see cref="StreamId"/> for a regeneration, <see cref="ProjectionName"/>
/// and <see cref="Generation"/> for a projection turn or activation.
/// The <see cref="Exception.InnerException"/> is what the commit threw. The caller's cancellation is
/// not a cause: it no longer applies once the commit begins.
/// </remarks>
public sealed class CommitNotConfirmedException : Exception
{
    /// <summary>Reports a regeneration whose commit began and was not acknowledged.</summary>
    /// <param name="streamId">The stream that was regenerated.</param>
    /// <param name="commitFailure">The exception the commit threw.</param>
    public CommitNotConfirmedException(Guid streamId, Exception commitFailure)
        : base(
            $"The commit for stream {streamId} was not confirmed; its writes may be durable.",
            commitFailure
        ) => StreamId = streamId;

    /// <summary>Reports a projection turn or activation whose commit began and was not
    /// acknowledged.</summary>
    /// <param name="projectionName">The projection's name.</param>
    /// <param name="generation">The generation that the turn advanced or the activation made
    /// active.</param>
    /// <param name="commitFailure">The exception the commit threw.</param>
    public CommitNotConfirmedException(
        string projectionName,
        string generation,
        Exception commitFailure
    )
        : base(
            $"The commit for projection {projectionName}, generation {generation}, was not confirmed; its writes may be durable.",
            commitFailure
        )
    {
        ProjectionName = projectionName;
        Generation = generation;
    }

    /// <summary>The stream that was regenerated, or null for a projection.</summary>
    public Guid? StreamId { get; }

    /// <summary>The projection's name, or null for a regeneration.</summary>
    public string? ProjectionName { get; }

    /// <summary>The generation that the turn advanced or the activation made active, or null for a
    /// regeneration.</summary>
    public string? Generation { get; }
}
