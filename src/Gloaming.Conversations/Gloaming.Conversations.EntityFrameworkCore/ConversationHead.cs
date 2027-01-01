namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>The highest sequence that a conversation has used, as it is stored.</summary>
/// <remarks>
/// An application maps it with
/// <see cref="ConversationTranscriptModelBuilderExtensions.ConfigureConversationHeads"/> when it
/// removes old entries. Each append then writes it in the same save as its entry, so that no
/// sequence is used again after its entry was removed, under the conditions in the remarks of <see
/// cref="ConversationTranscriptRetention.DeleteBatchAsync"/>. The application doesn't write it, and
/// deletes it only to let the numbering of a removed conversation start at 1 again.
/// </remarks>
public sealed class ConversationHead
{
    /// <summary>The key of the partition that the conversation belongs to, such as a tenant's.</summary>
    public string PartitionKey { get; init; } = "";

    /// <summary>The key of the conversation within its partition.</summary>
    public string ConversationKey { get; init; } = "";

    /// <summary>The sequence of the last entry that was appended, also when that entry is no longer
    /// stored.</summary>
    /// <remarks>An append that finds another value than the one it read is refused.</remarks>
    public long LastSequence { get; init; }
}
