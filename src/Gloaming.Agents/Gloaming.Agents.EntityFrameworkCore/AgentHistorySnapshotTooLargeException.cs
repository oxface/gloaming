namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>
/// A history snapshot's serialized messages exceed the provider's byte budget.
/// </summary>
/// <remarks>
/// The provider refused it before staging, so nothing was added or saved and the session keeps
/// its previous snapshot.
/// </remarks>
public sealed class AgentHistorySnapshotTooLargeException : InvalidOperationException
{
    /// <summary>
    /// Creates the refusal for a snapshot that requires <paramref name="bytes"/>.
    /// </summary>
    /// <param name="bytes">
    /// The UTF-8 byte length of the refused snapshot's serialized messages.
    /// </param>
    /// <param name="maxBytes">The provider's per-snapshot budget in UTF-8 bytes.</param>
    public AgentHistorySnapshotTooLargeException(int bytes, int maxBytes)
        : base(
            $"The history snapshot requires {bytes} UTF-8 bytes of serialized messages, "
                + $"exceeding the {maxBytes}-byte budget."
        )
    {
        Bytes = bytes;
        MaxBytes = maxBytes;
    }

    /// <summary>The UTF-8 byte length of the refused snapshot's serialized messages.</summary>
    public int Bytes { get; }

    /// <summary>The provider's per-snapshot budget in UTF-8 bytes.</summary>
    public int MaxBytes { get; }
}
