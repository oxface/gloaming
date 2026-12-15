using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Save rules for append-only records that each belong to one partition, named by a storage key.
/// </summary>
/// <remarks>
/// Agent history, agent checkpoints and conversation transcripts share these rules: their records
/// are never edited or deleted through the change tracker, and a context inserts records only into
/// the partition it admitted.
/// </remarks>
public static class PartitionedRecords
{
    /// <summary>The longest storage key, in UTF-16 code units, that <see cref="RequireKey"/> accepts.</summary>
    public const int MaxKeyLength = 200;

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
    /// Rejects a tracked record that is modified or deleted, and an inserted record whose partition
    /// isn't the admitted one.
    /// </summary>
    /// <typeparam name="TRecord">The append-only record type.</typeparam>
    /// <param name="database">The saving context, whose changes are already detected.</param>
    /// <param name="partitionOf">Returns a record's partition key.</param>
    /// <param name="partitionKey">
    /// Returns the context's admitted partition key. It is called once, and only when the save
    /// inserts a record; its result must pass <see cref="RequireKey"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">A record is changed, removed or foreign.</exception>
    /// <exception cref="ArgumentException">The admitted partition key isn't a valid storage key.</exception>
    public static void ValidateTracked<TRecord>(
        DbContext database,
        Func<TRecord, string> partitionOf,
        Func<string> partitionKey
    )
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(partitionOf);
        ArgumentNullException.ThrowIfNull(partitionKey);

        string? partition = null;
        foreach (var entry in database.ChangeTracker.Entries<TRecord>())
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

            if (!string.Equals(partitionOf(entry.Entity), partition, StringComparison.Ordinal))
                throw new InvalidOperationException("The record belongs to another partition.");
        }
    }
}
