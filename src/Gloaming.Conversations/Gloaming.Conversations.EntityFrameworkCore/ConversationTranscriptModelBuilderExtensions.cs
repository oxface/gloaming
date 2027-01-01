using System.Text;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Adds the conversation transcript to a consumer's EF model.</summary>
/// <remarks>
/// The mapping declares that the model's saves require the save guard for partitioned records,
/// which <c>AddPartitionedRecordsSaveGuard</c> of <c>Gloaming.EntityFrameworkCore</c>
/// registers.
/// </remarks>
public static class ConversationTranscriptModelBuilderExtensions
{
    /// <summary>Maps the transcript to one table of the consumer's schema.</summary>
    /// <remarks>
    /// Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps
    /// partition and conversation key columns with a maximum length of 200 characters; EF's SQLite
    /// provider declares no length. The primary key is named <c>pk_</c> and the table's name,
    /// and the unique index <c>ix_</c>, the table's name and <c>_sequence</c>.
    /// The mapping uses the supplied table name as given and checks the generated names
    /// before returning the builder. A later <c>ToTable</c> leaves those names unchanged.
    /// The mapping does not check later calls to <c>ToTable</c>, <c>HasName</c> or
    /// <c>HasDatabaseName</c>. Choosing shorter names later cannot prevent a refusal here.
    /// </remarks>
    /// <param name="model">The model of the context that stores the entries.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <returns>The entry's entity builder, for further mapping.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema"/> or <paramref name="table"/> is blank, or the name of the index
    /// has more UTF-8 bytes than the provider's maximum identifier length.
    /// </exception>
    public static EntityTypeBuilder<ConversationEntry> ConfigureConversationTranscript(
        this ModelBuilder model,
        string schema,
        string table = "conversation_entries"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        string index = $"ix_{table}_sequence";
        RequireNameWithinLimit(model, table, index);
        PartitionedRecords.RequireSaveGuard(model);
        var row = model.Entity<ConversationEntry>();
        row.ToTable(table, schema);
        row.HasKey(x => new
            {
                x.PartitionKey,
                x.ConversationKey,
                x.Id,
            })
            .HasName($"pk_{table}");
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
            .IsUnique()
            .HasDatabaseName(index);
        row.Property(x => x.Sequence).HasColumnName("sequence");
        row.Property(x => x.Type)
            .HasColumnName("type")
            .HasMaxLength(ConversationEntry.MaxTypeLength);
        row.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        row.Property(x => x.SchemaVersion).HasColumnName("schema_version");
        row.Property(x => x.Payload).HasColumnName("payload").IsRequired();
        row.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        return row;
    }

    /// <summary>Maps the highest used sequence of each conversation to one table of the consumer's
    /// schema.</summary>
    /// <remarks>
    /// <para>
    /// For an application that removes old entries: <see
    /// cref="ConversationTranscriptRetention.DeleteBatchAsync"/> requires this mapping. Map the
    /// heads beside the transcript in every context that appends, those of a context factory
    /// included, and to the same schema and table in each. Keep the concurrency token. Neither a
    /// query filter nor a row security policy may hide the head or the highest stored entry of a
    /// conversation from a context that appends, also when that entry is old and the application's
    /// own screens hide it. Each append then also writes the head of its conversation. The remarks
    /// of the removal say what has to happen before the first one.
    /// </para>
    /// <para>
    /// Names every column in <c>snake_case</c>, the partition column <c>partition_key</c>. Maps the
    /// key columns with a maximum length of 200 characters; EF's SQLite provider declares no length.
    /// The primary key is named <c>pk_</c> and the table's name. The mapping uses the supplied table
    /// name as given and checks the generated key name before returning the builder. A later
    /// <c>ToTable</c> leaves the key name unchanged. The mapping does not check later calls to
    /// <c>ToTable</c> or <c>HasName</c>. Choosing a shorter key name later cannot prevent a refusal
    /// here.
    /// </para>
    /// </remarks>
    /// <param name="model">The model of the context that stores the entries.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <returns>The head's entity builder, for further mapping.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="model"/>, <paramref name="schema"/> or <paramref name="table"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema"/> or <paramref name="table"/> is blank, or the name of the primary key
    /// has more UTF-8 bytes than the provider's maximum identifier length.
    /// </exception>
    public static EntityTypeBuilder<ConversationHead> ConfigureConversationHeads(
        this ModelBuilder model,
        string schema,
        string table = "conversation_heads"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);

        string key = $"pk_{table}";
        RequireNameWithinLimit(model, table, key);
        var row = model.Entity<ConversationHead>();
        row.ToTable(table, schema);
        row.HasKey(x => new { x.PartitionKey, x.ConversationKey }).HasName(key);
        row.Property(x => x.PartitionKey)
            .HasColumnName("partition_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.ConversationKey)
            .HasColumnName("conversation_key")
            .HasMaxLength(PartitionedRecords.MaxKeyLength);
        row.Property(x => x.LastSequence).HasColumnName("last_sequence").IsConcurrencyToken();
        return row;
    }

    // EF passes a longer name on, and PostgreSQL would cut it to 63 bytes.
    private static void RequireNameWithinLimit(ModelBuilder model, string table, string name)
    {
        int limit = model.Model.GetMaxIdentifierLength();
        if (Encoding.UTF8.GetByteCount(name) > limit)
            throw new ArgumentException(
                $"Use a shorter table name: '{name}' exceeds the limit of {limit} bytes for a name.",
                nameof(table)
            );
    }
}
