using Gloaming.EntityFrameworkCore.CapabilityAuthoring;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>One visible entry of a conversation, as it is stored.</summary>
/// <remarks>
/// Entries are appended and then neither edited nor deleted through the change tracker. The
/// consumer owns the table's schema, decides who may read it and owns the transaction.
/// </remarks>
public sealed class ConversationEntry : IPartitionedRecord
{
    internal const int MaxTypeLength = 100;

    /// <summary>The key of the partition that the entry belongs to, such as a tenant's.</summary>
    public string PartitionKey { get; init; } = "";

    /// <summary>The key of the conversation within its partition.</summary>
    public string ConversationKey { get; init; } = "";

    /// <summary>
    /// The entry's ID, which the consumer assigns, unique within its conversation.
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>The entry's position in its conversation, from 1.</summary>
    public long Sequence { get; init; }

    /// <summary>The consumer's name for the kind of payload.</summary>
    /// <remarks>At most 100 characters when appended.</remarks>
    public string Type { get; init; } = "";

    /// <summary>The consumer's version of the payload's shape, from 1.</summary>
    public int SchemaVersion { get; init; }

    /// <summary>The entry's content as JSON text.</summary>
    public string Payload { get; init; } = "";

    /// <summary>When the entry happened, as the consumer gave it, converted to UTC.</summary>
    public DateTimeOffset OccurredAt { get; init; }
}
