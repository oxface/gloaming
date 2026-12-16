using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Explicit module-owned mapping and tracked-save validation.</summary>
public static class ConversationTranscriptModelExtensions
{
    internal const string CapabilityKey = "conversation-transcript";

    /// <summary>Maps this capability independently into the consumer's schema and requires its save validation.</summary>
    /// <remarks>Maps partition and conversation key columns with a maximum length of 200 characters; EF's SQLite provider declares no length.</remarks>
    public static EntityTypeBuilder<ConversationEntry> ConfigureConversationTranscript(
        this ModelBuilder model,
        string schema,
        string table = "conversation_entries"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        model.RequireGloamingCapability(
            ConversationTranscriptModelExtensions.CapabilityKey,
            nameof(ConversationTranscriptCapabilityRegistration.AddConversationTranscriptValidation)
        );
        var row = model.Entity<ConversationEntry>();
        row.ToTable(table, schema);
        row.HasKey(x => new
        {
            x.PartitionKey,
            x.ConversationKey,
            x.Id,
        });
        row.Property(x => x.PartitionKey).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey).HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.HasIndex(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.Sequence,
            })
            .IsUnique();
        row.Property(x => x.Type).HasMaxLength(100);
        row.Property(x => x.Id).ValueGeneratedNever();
        row.Property(x => x.Payload).IsRequired();
        return row;
    }
}
