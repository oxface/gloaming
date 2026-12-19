using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Save rules for append-only records that each belong to one partition, named by a storage key.
/// </summary>
/// <remarks>
/// Agent history, agent checkpoints and conversation transcripts share these rules: their records
/// are never edited or deleted through the change tracker, and a context inserts records only into
/// the partition it admitted. A mapping of an <see cref="IPartitionedRecord"/> calls
/// <see cref="RequireValidation"/>, and the consumer registers
/// <see cref="PartitionedRecordsCapabilityRegistration.AddPartitionedRecordsValidation"/> once per
/// context.
/// </remarks>
public static class PartitionedRecords
{
    internal const string CapabilityKey = "partitioned-records";

    /// <summary>The longest storage key, in UTF-16 code units, that <see cref="RequireKey"/> accepts.</summary>
    public const int MaxKeyLength = 200;

    /// <summary>
    /// Declares that the model's saves require
    /// <see cref="PartitionedRecordsCapabilityRegistration.AddPartitionedRecordsValidation"/>.
    /// Repeated calls declare it once.
    /// </summary>
    /// <param name="model">The model that maps a partitioned record.</param>
    public static void RequireValidation(ModelBuilder model) =>
        model.RequireGloamingCapability(
            CapabilityKey,
            nameof(PartitionedRecordsCapabilityRegistration.AddPartitionedRecordsValidation)
        );

    /// <summary>Requires a nonblank storage key of at most <see cref="MaxKeyLength"/> characters.</summary>
    /// <param name="value">The storage key.</param>
    /// <param name="paramName">The caller's parameter name for the failure.</param>
    /// <exception cref="ArgumentException">The key is null, blank or too long.</exception>
    public static void RequireKey(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);

        if (value.Length > MaxKeyLength)
            throw new ArgumentException("Storage keys must not exceed 200 characters.", paramName);
    }

    /// <summary>
    /// Rejects a tracked <see cref="IPartitionedRecord"/> that is modified or deleted, and an
    /// inserted one whose partition isn't the admitted one.
    /// </summary>
    /// <param name="database">The saving context, as a Validate binding receives it.</param>
    /// <param name="partitionKey">
    /// Returns the context's admitted partition key. It is called once, and only when the save
    /// inserts a record; its result must pass <see cref="RequireKey"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">A record is changed, removed or foreign.</exception>
    /// <exception cref="ArgumentException">The admitted partition key isn't a valid storage key.</exception>
    public static void ValidateTracked(DbContext database, Func<string> partitionKey)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(partitionKey);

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
