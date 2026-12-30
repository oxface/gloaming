using Gloaming.EntityFrameworkCore.CapabilityAuthoring;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>The history of an agent session after one agent run, as it is stored.</summary>
/// <remarks>
/// Snapshots are inserted and then neither edited nor deleted through the change tracker. The
/// consumer owns the table's schema, decides who may read it and owns the transaction.
/// </remarks>
public sealed class AgentHistorySnapshot : IPartitionedRecord
{
    /// <summary>
    /// The key of the partition that the snapshot belongs to, such as a tenant's.
    /// </summary>
    public string PartitionKey { get; init; } = "";

    /// <summary>The key of the conversation within its partition.</summary>
    public string ConversationKey { get; init; } = "";

    /// <summary>The key of the agent whose history this is.</summary>
    public string AgentKey { get; init; } = "";

    /// <summary>The key of the agent session history that the snapshot belongs to.</summary>
    public string SessionKey { get; init; } = "";

    /// <summary>The snapshot's ID, which the session state refers to.</summary>
    public string Id { get; init; } = "";

    /// <summary>The ID of the snapshot this one followed, or null for the first.</summary>
    public string? ParentId { get; init; }

    /// <summary>The messages of the history as JSON text.</summary>
    public string Messages { get; init; } = "";

    /// <summary>When the provider wrote the snapshot, in UTC, by its clock.</summary>
    /// <remarks>It is not the commit time.</remarks>
    public DateTimeOffset RecordedAt { get; init; }
}
