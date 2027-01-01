using System.Data;
using System.Globalization;
using System.Transactions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Deletes old transcript entries, only when the consumer calls it.</summary>
/// <remarks>
/// The last entry of a conversation is never deleted. The model has to map the heads of the
/// conversations, with
/// <see cref="ConversationTranscriptModelBuilderExtensions.ConfigureConversationHeads"/>.
/// </remarks>
public static class ConversationTranscriptRetention
{
    private const int MaxBatchSize = 1000;

    /// <summary>Deletes one bounded batch of old entries across the conversations of a partition, on
    /// the caller's transaction.</summary>
    /// <remarks>
    /// <para>
    /// A batch takes the oldest entries first, and of entries with the same time the one with the
    /// lower sequence. The entry with the highest sequence of each conversation stays, however old
    /// it is. A cutoff in the future is not refused: it makes every other entry of the partition
    /// eligible.
    /// </para>
    /// <para>
    /// The caller commits; deletion takes effect then. Commit each batch and repeat while the batch
    /// is full. The delete is one statement that goes around the change tracker and the save guard:
    /// database grants and row security decide what it may delete, and entries that the context
    /// tracks stay tracked.
    /// </para>
    /// <para>
    /// No sequence is used twice, at any isolation level and also when appends overlap, under four
    /// conditions. Every context that appends maps the same table of heads. Neither a query filter
    /// nor a row security policy hides the head or the highest stored entry of a conversation from
    /// such a context, also when that entry is old and the application's own screens hide it. The
    /// application rolls back the transaction of a refused append. And it has paused all appends
    /// once after the last host without the heads stopped: every open transaction that can append
    /// has ended, on the hosts with the heads too, before the next one begins. So apply the
    /// migration, grant the rights, deploy every host that appends, pause the appends, and only
    /// then start the removal. The call checks only the model of <paramref name="database"/>, and
    /// can't tell whether the rest was done.
    /// </para>
    /// <para>
    /// The removal neither reads nor writes the heads. Its login needs <c>SELECT</c> and <c>DELETE</c>
    /// on the entries and no right on the heads. The login that appends needs <c>SELECT</c>,
    /// <c>INSERT</c> and <c>UPDATE</c> on the heads.
    /// </para>
    /// <para>
    /// To remove a whole conversation, the application deletes its rows itself. The numbering continues
    /// if it keeps the head, which has to be up to date before the last entry is deleted: when the head
    /// is missing or lower than that entry, append one more entry first. The numbering starts at 1 again
    /// if the application deletes the head too, which is safe only when no reader keeps a cursor and no
    /// append is open.
    /// </para>
    /// <para>
    /// The mapping has no index on the time, so a batch can read the whole table. Where the database
    /// stores the time as text, the comparison relies on times in UTC, as an append stores them.
    /// </para>
    /// </remarks>
    /// <param name="database">The caller's context, whose model maps the transcript and the
    /// heads.</param>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the job may use.
    /// </param>
    /// <param name="occurredBefore">Deletes entries that happened before this instant.</param>
    /// <param name="batchSize">The most entries to delete, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <returns>The number of entries deleted in the transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="batchSize"/> is not from 1 to 1000.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, its
    /// transaction reads uncommitted entries, an ambient transaction is current, or the context's model
    /// does not map the transcript or the heads; nothing is deleted.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the delete completed. The exception of EF or the driver, if
    /// there was one, is the inner exception. Roll the transaction back. SQLite doesn't interrupt a
    /// wait for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.
    /// </exception>
    public static async Task<int> DeleteBatchAsync(
        DbContext database,
        string partitionKey,
        DateTimeOffset occurredBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));
        if (batchSize is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        RequireHeads(database);
        RequireTransaction(database);

        var entries = database.Set<ConversationEntry>();
        // An uncommitted append is not seen as a later entry, so the entry it counts from stays.
        var removable = entries.Where(x =>
            x.PartitionKey == partitionKey
            && entries.Any(later =>
                later.PartitionKey == x.PartitionKey
                && later.ConversationKey == x.ConversationKey
                && later.Sequence > x.Sequence
            )
        );

        return await CallerCancellation.AwaitAndTranslateAsync(
            OldestBefore(removable, entries.EntityType, occurredBefore.ToUniversalTime())
                .Take(batchSize)
                .ExecuteDeleteAsync(cancellationToken),
            cancellationToken
        );
    }

    // Without them, an append could take the sequence of an entry that this call deletes.
    private static void RequireHeads(DbContext database)
    {
        if (database.Model.FindEntityType(typeof(ConversationHead)) is null)
            throw new InvalidOperationException(
                "A transcript removal requires a model that maps the conversation heads. "
                    + $"Call {nameof(ConversationTranscriptModelBuilderExtensions.ConfigureConversationHeads)} in every context that appends."
            );
    }

    private static void RequireTransaction(DbContext database)
    {
        var transaction = CallerTransaction.FindOpen(database);
        if (transaction is null || Transaction.Current is not null)
            throw new InvalidOperationException(
                "A transcript removal requires the caller's open transaction without an ambient transaction."
            );

        // It would take an append that can still roll back for the later entry, and delete the last
        // committed one.
        if (transaction.GetDbTransaction().IsolationLevel == IsolationLevel.ReadUncommitted)
            throw new InvalidOperationException(
                "A transcript removal requires a transaction that reads only committed entries."
            );
    }

    // EF refuses to compare or order times that it stores as text without a converter. It writes them
    // in one format, in which the text order of UTC times is their order in time: a fraction loses its
    // trailing zeros, and the offset's plus sign sorts before the point and before every digit. The
    // casts through object tell EF to use the stored text, and add nothing to the statement.
    private static IQueryable<ConversationEntry> OldestBefore(
        IQueryable<ConversationEntry> entries,
        IEntityType mapping,
        DateTimeOffset cutoff
    )
    {
        var time = mapping
            .GetProperty(nameof(ConversationEntry.OccurredAt))
            .GetRelationalTypeMapping();
        if (
            time.Converter is not null
            || !time.StoreType.Equals("TEXT", StringComparison.OrdinalIgnoreCase)
        )
            return entries
                .Where(x => x.OccurredAt < cutoff)
                .OrderBy(x => x.OccurredAt)
                .ThenBy(x => x.Sequence);

        string text = cutoff.ToString(
            "yyyy-MM-dd HH:mm:ss.FFFFFFFzzz",
            CultureInfo.InvariantCulture
        );
        return entries
            .Where(x => ((string)(object)x.OccurredAt).CompareTo(text) < 0)
            .OrderBy(x => (string)(object)x.OccurredAt)
            .ThenBy(x => x.Sequence);
    }
}
