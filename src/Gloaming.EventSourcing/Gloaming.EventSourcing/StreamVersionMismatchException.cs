namespace Gloaming.EventSourcing;

/// <summary>
/// The stream is not at the version the caller expected or observed. A command whose expected
/// version is stale stays stale after a reload: decide again from the current version or report a
/// conflict to the caller that supplied it.
/// </summary>
public sealed class StreamVersionMismatchException : InvalidOperationException
{
    /// <summary>Reports the expected version and the version found.</summary>
    /// <param name="expected">The version the caller expected.</param>
    /// <param name="actual">The version found, or null when the stream does not exist.</param>
    public StreamVersionMismatchException(long expected, long? actual)
        : base(
            actual is null
                ? $"The stream was expected at version {expected} but does not exist."
                : $"The stream was expected at version {expected} but is at version {actual}."
        )
    {
        Expected = expected;
        Actual = actual;
    }

    /// <summary>The version the caller expected.</summary>
    public long Expected { get; }

    /// <summary>The version found, or null when the stream does not exist.</summary>
    public long? Actual { get; }
}
