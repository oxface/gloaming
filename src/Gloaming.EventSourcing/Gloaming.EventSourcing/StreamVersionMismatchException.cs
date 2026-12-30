namespace Gloaming.EventSourcing;

/// <summary>A stream is not at the version that the caller expected or observed.</summary>
/// <remarks>A command whose expected version is stale stays stale after a reload: decide again from
/// the current version, or report a conflict to the caller that supplied it.</remarks>
public sealed class StreamVersionMismatchException : InvalidOperationException
{
    /// <summary>Reports the stream, the expected version and the version found.</summary>
    /// <param name="streamId">The stream's ID.</param>
    /// <param name="expectedVersion">The version the caller expected.</param>
    /// <param name="observedVersion">The version found, or null when the stream does not
    /// exist.</param>
    public StreamVersionMismatchException(
        Guid streamId,
        long expectedVersion,
        long? observedVersion
    )
        : base(
            observedVersion is null
                ? $"Stream {streamId} was expected at version {expectedVersion} but does not exist."
                : $"Stream {streamId} was expected at version {expectedVersion} but is at version {observedVersion}."
        )
    {
        StreamId = streamId;
        ExpectedVersion = expectedVersion;
        ObservedVersion = observedVersion;
    }

    /// <summary>The stream's ID.</summary>
    public Guid StreamId { get; }

    /// <summary>The version the caller expected.</summary>
    public long ExpectedVersion { get; }

    /// <summary>The version found, or null when the stream does not exist.</summary>
    public long? ObservedVersion { get; }
}
