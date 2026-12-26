using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Save rules for append-only records that each belong to one partition, named by a storage key.
/// </summary>
/// <remarks>
/// Agent history, agent checkpoints and conversation transcripts share these rules: their records
/// are never edited or deleted through the change tracker, and a context inserts records only into
/// the partition that its registered selector returns. A mapping of an
/// <see cref="IPartitionedRecord"/> calls <see cref="RequireSaveGuard"/>, and the consumer
/// registers
/// <see cref="PartitionedRecordsServiceCollectionExtensions.AddPartitionedRecordsSaveGuard"/> once
/// per context, whose save guard rejects a tracked record that is modified or deleted, and an
/// inserted one of another partition.
/// </remarks>
public static class PartitionedRecords
{
    internal const string CapabilityKey = "partitioned-records";

    /// <summary>The longest storage key, in UTF-16 code units, that <see cref="RequireKey"/> accepts.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>
    /// Declares that the model's saves require
    /// <see cref="PartitionedRecordsServiceCollectionExtensions.AddPartitionedRecordsSaveGuard"/>.
    /// </summary>
    /// <remarks>Repeated calls declare it once.</remarks>
    /// <param name="model">The model that maps a partitioned record.</param>
    public static void RequireSaveGuard(ModelBuilder model) =>
        model.HasSaveCapability(
            CapabilityKey,
            nameof(PartitionedRecordsServiceCollectionExtensions.AddPartitionedRecordsSaveGuard)
        );

    /// <summary>Requires a nonblank storage key of at most <see cref="MaxKeyLength"/> UTF-16 code
    /// units.</summary>
    /// <param name="value">The storage key.</param>
    /// <param name="paramName">The caller's parameter name for the failure.</param>
    /// <exception cref="ArgumentException">The key is null, blank or too long.</exception>
    public static void RequireKey(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);

        if (value.Length > MaxKeyLength)
            throw new ArgumentException("Storage keys must not exceed 200 characters.", paramName);
    }

    // The registered save guard. The partition is resolved once, and only when the save inserts a
    // record.
    internal static void ValidateTracked(DbContext database, Func<string> partitionKey)
    {
        string? partition = null;
        foreach (var entry in database.ChangeTracker.Entries<IPartitionedRecord>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Retained records are immutable.");

            if (entry.State != EntityState.Added)
                continue;

            if (partition is null)
            {
                partition = partitionKey();
                RequireKey(partition, nameof(partitionKey));
            }

            if (!string.Equals(entry.Entity.PartitionKey, partition, StringComparison.Ordinal))
                throw new InvalidOperationException("The record belongs to another partition.");
        }
    }
}
