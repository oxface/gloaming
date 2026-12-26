namespace Gloaming.EventSourcing;

/// <summary>A stream is not at the version that the caller expected or observed.</summary>
/// <remarks>A command whose expected version is stale stays stale after a reload: decide again from
/// the current version, or report a conflict to the caller that supplied it.</remarks>
public sealed class StreamVersionMismatchException : InvalidOperationException
{
    /// <summary>Reports the stream, the expected version and the version found.</summary>
    /// <param name="streamId">The stream's ID.</param>
    /// <param name="expected">The version the caller expected.</param>
    /// <param name="actual">The version found, or null when the stream does not exist.</param>
    public StreamVersionMismatchException(Guid streamId, long expected, long? actual)
        : base(
            actual is null
                ? $"Stream {streamId} was expected at version {expected} but does not exist."
                : $"Stream {streamId} was expected at version {expected} but is at version {actual}."
        )
    {
        StreamId = streamId;
        Expected = expected;
        Actual = actual;
    }

    /// <summary>The stream's ID.</summary>
    public Guid StreamId { get; }

    /// <summary>The version the caller expected.</summary>
    public long Expected { get; }

    /// <summary>The version found, or null when the stream does not exist.</summary>
    public long? Actual { get; }
}
