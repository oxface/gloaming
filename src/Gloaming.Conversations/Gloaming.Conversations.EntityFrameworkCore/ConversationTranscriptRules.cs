using Microsoft.EntityFrameworkCore;

namespace Gloaming.Conversations.EntityFrameworkCore;

// The package's one owner of the storage-key bound and the retained-record save rules.
// Agent history and checkpoints keep their own copies: the packages share no Gloaming
// dependency apart from the feature-independent save coordinator (ADR 0031, ADR 0044).
internal static class ConversationTranscriptRules
{
    internal const string CapabilityKey = "conversation-transcript";

    internal const int MaxKeyLength = 200;

    internal static void RequireKey(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);

        if (value.Length > MaxKeyLength)
            throw new ArgumentException("Storage keys must not exceed 200 characters.", paramName);
    }

    // Callers detect changes first. The partition is resolved only for an inserted record.
    internal static void ValidateTracked(DbContext database, Func<string> partitionKey)
    {
        string? partition = null;
        foreach (var entry in database.ChangeTracker.Entries<ConversationEntry>())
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
