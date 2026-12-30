using Gloaming.EntityFrameworkCore.CapabilityAuthoring;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>One workflow checkpoint of a conversation, as it is stored.</summary>
/// <remarks>
/// Checkpoints are inserted and then neither edited nor deleted through the change tracker. The
/// consumer owns the table's schema, decides who may read it and owns the transaction.
/// </remarks>
public sealed class AgentCheckpoint : IPartitionedRecord
{
    /// <summary>
    /// The key of the partition that the checkpoint belongs to, such as a tenant's.
    /// </summary>
    public string PartitionKey { get; init; } = "";

    /// <summary>The key of the conversation within its partition.</summary>
    public string ConversationKey { get; init; } = "";

    /// <summary>The ID of the MAF workflow session.</summary>
    public string SessionId { get; init; } = "";

    /// <summary>The checkpoint's ID.</summary>
    public string CheckpointId { get; init; } = "";

    /// <summary>
    /// The ID of the checkpoint this one followed, or null when it has no parent.
    /// </summary>
    public string? ParentId { get; init; }

    /// <summary>The checkpoint's position among its session's checkpoints, from 1.</summary>
    public long Sequence { get; init; }

    /// <summary>The checkpoint as MAF serialized it, as JSON text.</summary>
    public string Payload { get; init; } = "";

    /// <summary>When the store wrote the checkpoint, in UTC, by its clock.</summary>
    /// <remarks>It is not the commit time.</remarks>
    public DateTimeOffset RecordedAt { get; init; }
}
