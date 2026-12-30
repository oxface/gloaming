using System.Text;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Adds the agent history to a consumer's EF model.</summary>
/// <remarks>
/// The mapping declares that the model's saves require the save guard for partitioned records,
/// which <c>AddPartitionedRecordsSaveGuard</c> of <c>Gloaming.EntityFrameworkCore</c>
/// registers.
/// </remarks>
public static class AgentHistoryModelBuilderExtensions
{
    /// <summary>Maps the history snapshots to one table of the consumer's schema.</summary>
    /// <remarks>
    /// Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps key
    /// and parent-reference columns with a maximum length of 200 characters; EF's SQLite provider
    /// declares no length. The primary key is named <c>pk_</c> and the table's name.
    /// The mapping uses the supplied table name as given and checks the generated key name
    /// before returning the builder. A later <c>ToTable</c> leaves the key name unchanged.
    /// The mapping does not check later calls to <c>ToTable</c> or <c>HasName</c>.
    /// Choosing a shorter key name later cannot prevent a refusal here.
    /// </remarks>
    /// <param name="model">The model of the context that stores the snapshots.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <returns>The snapshot's entity builder, for further mapping.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema"/> or <paramref name="table"/> is blank, or the name of the primary key
    /// has more UTF-8 bytes than the provider's maximum identifier length.
    /// </exception>
    public static EntityTypeBuilder<AgentHistorySnapshot> ConfigureAgentHistory(
        this ModelBuilder model,
        string schema,
        string table = "agent_history"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        // EF passes a longer name on, and PostgreSQL would cut it to 63 bytes.
        string key = $"pk_{table}";
        int limit = model.Model.GetMaxIdentifierLength();
        if (Encoding.UTF8.GetByteCount(key) > limit)
            throw new ArgumentException(
                $"Use a shorter table name: '{key}' exceeds the limit of {limit} bytes for a name.",
                nameof(table)
            );

        PartitionedRecords.RequireSaveGuard(model);
        var row = model.Entity<AgentHistorySnapshot>();
        row.ToTable(table, schema);
        row.HasKey(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.Id,
            })
            .HasName(key);
        row.Property(x => x.PartitionKey)
            .HasColumnName("partition_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey)
            .HasColumnName("conversation_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.AgentKey)
            .HasColumnName("agent_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.SessionKey)
            .HasColumnName("session_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Id).HasColumnName("id").HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ParentId)
            .HasColumnName("parent_id")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.Messages).HasColumnName("messages").IsRequired();
        row.Property(x => x.RecordedAt).HasColumnName("recorded_at");
        return row;
    }
}
