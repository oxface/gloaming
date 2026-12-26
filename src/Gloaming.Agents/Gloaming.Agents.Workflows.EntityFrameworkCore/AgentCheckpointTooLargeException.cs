namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>A checkpoint's JSON text exceeds the store's byte budget.</summary>
/// <remarks>The store refused it before staging, so nothing was added or saved.</remarks>
public sealed class AgentCheckpointTooLargeException : InvalidOperationException
{
    /// <summary>
    /// Creates the refusal for a checkpoint that requires <paramref name="bytes"/>.
    /// </summary>
    /// <param name="bytes">The UTF-8 byte length of the refused checkpoint's JSON text.</param>
    /// <param name="maxBytes">The store's per-checkpoint budget in UTF-8 bytes.</param>
    public AgentCheckpointTooLargeException(int bytes, int maxBytes)
        : base(
            $"The checkpoint requires {bytes} UTF-8 bytes of JSON, "
                + $"exceeding the {maxBytes}-byte budget."
        )
    {
        Bytes = bytes;
        MaxBytes = maxBytes;
    }

    /// <summary>The UTF-8 byte length of the refused checkpoint's JSON text.</summary>
    public int Bytes { get; }

    /// <summary>The store's per-checkpoint budget in UTF-8 bytes.</summary>
    public int MaxBytes { get; }
}
