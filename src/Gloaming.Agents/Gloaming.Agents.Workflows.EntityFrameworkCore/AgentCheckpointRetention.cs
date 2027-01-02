using System.Transactions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Deletes old workflow checkpoints, only when the consumer calls it.</summary>
/// <remarks>
/// The newest checkpoints of each workflow session always stay, and so do those that the caller names.
/// </remarks>
public static class AgentCheckpointRetention
{
    private const int MaxBatchSize = 1000;

    /// <summary>Deletes one bounded batch of old checkpoints of a conversation, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// <para>
    /// A checkpoint is deleted when it was recorded before the cutoff, at least
    /// <paramref name="keepNewest"/> checkpoints of its workflow session have a higher sequence, and
    /// the caller doesn't name it. A batch takes the oldest checkpoints first, across all workflow
    /// sessions of the conversation. A cutoff in the future is not refused.
    /// </para>
    /// <para>
    /// Name every checkpoint that can still be resumed, such as the one of each
    /// <c>PendingWorkflowRequest</c> that waits for an answer. A turn that failed can have left newer
    /// checkpoints than the one that the application continues from, so that one need not be among the
    /// newest. A deleted checkpoint can't be resumed any more.
    /// </para>
    /// <para>
    /// A workflow that is hosted as an agent and has a checkpoint store of its own keeps only a
    /// reference to a checkpoint in its session, and so does the checkpoint of an outer workflow with
    /// that agent. Name the checkpoint that it refers to, or this call deletes it without an error.
    /// </para>
    /// <para>
    /// The checkpoint with the highest sequence of a session always stays, because the next one counts
    /// from it: without it the numbering would start at 1 again. So <paramref name="keepNewest"/> is at
    /// least 1.
    /// </para>
    /// <para>
    /// Hold the lock or the lease that serializes the turns of the conversation, from reading what is
    /// current until the commit. Read it from a view taken after the lock was obtained: on PostgreSQL, a
    /// transaction at RepeatableRead or Serializable that waited for the lock still sees what was
    /// current before. Use ReadCommitted, or take the lock before the transaction begins.
    /// </para>
    /// <para>
    /// Let the cutoff lie further back than twice the longest time for
    /// which a transaction that writes checkpoints stays open, plus the largest difference between the
    /// clocks of the hosts. Otherwise a write that works from an older view can store its checkpoint
    /// under a deleted one's sequence, before newer ones. The call checks neither the lock nor the age.
    /// </para>
    /// <para>
    /// The caller commits; deletion takes effect then. Commit each batch and repeat while the batch is
    /// full. The call reads the keys, sequences and times of the conversation's checkpoints, without the
    /// payloads, and then deletes with one statement that goes around the change tracker and the save
    /// guard: database grants and row security decide what it may delete, and checkpoints that the
    /// context tracks stay tracked. It waits for a row that another transaction holds.
    /// </para>
    /// </remarks>
    /// <param name="database">The caller's context, whose model maps the checkpoints.</param>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the job may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the job may use.
    /// </param>
    /// <param name="current">
    /// The checkpoints to keep whatever their age. Empty when nothing of the conversation is resumed.
    /// </param>
    /// <param name="keepNewest">How many of the newest checkpoints of each workflow session stay, at
    /// least 1.</param>
    /// <param name="recordedBefore">Deletes checkpoints recorded before this instant.</param>
    /// <param name="batchSize">The most checkpoints to delete, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of checkpoints deleted in the transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> or
    /// <paramref name="current"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="keepNewest"/> is below 1, or <paramref name="batchSize"/> is not from 1 to 1000.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, its
    /// transaction reads uncommitted checkpoints, an ambient transaction is current, or the context's
    /// model does not map the checkpoints; nothing is deleted.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the delete completed. The exception of EF or the driver, if
    /// there was one, is the inner exception. Roll the transaction back. SQLite doesn't interrupt a
    /// wait for a lock: there the call ends only when the lock is released or the command timeout
    /// passes.
    /// </exception>
    public static async Task<int> DeleteBatchAsync(
        DbContext database,
        string partitionKey,
        string conversationKey,
        IReadOnlyCollection<CheckpointInfo> current,
        int keepNewest,
        DateTimeOffset recordedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));
        PartitionedRecords.RequireKey(conversationKey, nameof(conversationKey));
        ArgumentNullException.ThrowIfNull(current);
        ArgumentOutOfRangeException.ThrowIfLessThan(keepNewest, 1);
        if (batchSize is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        RequireTransaction(database);

        var checkpoints = database
            .Set<AgentCheckpoint>()
            .Where(x => x.PartitionKey == partitionKey && x.ConversationKey == conversationKey);
        var stored = await CallerCancellation.AwaitAndTranslateAsync(
            checkpoints
                .Select(x => new
                {
                    x.SessionId,
                    x.CheckpointId,
                    x.Sequence,
                    x.RecordedAt,
                })
                .ToArrayAsync(cancellationToken),
            cancellationToken
        );

        // SQL Server's default collation finds a checkpoint by an ID in another case too.
        var named = current.Select(x => x.CheckpointId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] removed =
        [
            .. stored
                .GroupBy(x => x.SessionId, StringComparer.Ordinal)
                .SelectMany(session => session.OrderByDescending(x => x.Sequence).Skip(keepNewest))
                .Where(x => x.RecordedAt < recordedBefore && !named.Contains(x.CheckpointId))
                .OrderBy(x => x.RecordedAt)
                .ThenBy(x => x.Sequence)
                .Take(batchSize)
                .Select(x => x.CheckpointId),
        ];
        if (removed.Length == 0)
            return 0;

        return await CallerCancellation.AwaitAndTranslateAsync(
            checkpoints
                .Where(x => removed.Contains(x.CheckpointId))
                .ExecuteDeleteAsync(cancellationToken),
            cancellationToken
        );
    }

    private static void RequireTransaction(DbContext database)
    {
        var transaction = CallerTransaction.FindOpen(database);
        if (transaction is null || Transaction.Current is not null)
            throw new InvalidOperationException(
                "A checkpoint removal requires the caller's open transaction without an ambient transaction."
            );

        // It would count a checkpoint that can still roll back among the newest, and delete one that
        // is committed.
        if (transaction.GetDbTransaction().IsolationLevel == IsolationLevel.ReadUncommitted)
            throw new InvalidOperationException(
                "A checkpoint removal requires a transaction that reads only committed checkpoints."
            );
    }
}
