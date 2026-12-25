using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping, which requires the save guard for partitioned records.</summary>
public static class ConversationTranscriptModelBuilderExtensions
{
    /// <summary>Maps this capability independently into the consumer's schema and requires its save guard.</summary>
    /// <remarks>Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps partition and conversation key columns with a maximum length of 200 characters; EF's SQLite provider declares no length.</remarks>
    public static EntityTypeBuilder<ConversationEntry> ConfigureConversationTranscript(
        this ModelBuilder model,
        string schema,
        string table = "conversation_entries"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        PartitionedRecords.RequireSaveGuard(model);
        var row = model.Entity<ConversationEntry>();
        row.ToTable(table, schema);
        row.HasKey(x => new
        {
            x.PartitionKey,
            x.ConversationKey,
            x.Id,
        });
        row.Property(x => x.PartitionKey)
            .HasColumnName("partition_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey)
            .HasColumnName("conversation_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.HasIndex(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.Sequence,
            })
            .IsUnique();
        row.Property(x => x.Sequence).HasColumnName("sequence");
        row.Property(x => x.Type).HasColumnName("type").HasMaxLength(100);
        row.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        row.Property(x => x.SchemaVersion).HasColumnName("schema_version");
        row.Property(x => x.Payload).HasColumnName("payload").IsRequired();
        row.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        return row;
    }
}
