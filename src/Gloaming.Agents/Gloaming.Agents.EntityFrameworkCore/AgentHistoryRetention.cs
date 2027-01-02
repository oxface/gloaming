using System.Text.Json;
using System.Transactions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Deletes old history snapshots, only when the consumer calls it.</summary>
/// <remarks>
/// The newest snapshots of each agent session always stay, and so do those that the caller names.
/// </remarks>
public static class AgentHistoryRetention
{
    private const int MaxBatchSize = 1000;

    /// <summary>What the key of the provider's state in an agent session starts with, before the
    /// agent key.</summary>
    internal const string StateKeyPrefix = "gloaming:history:";

    /// <summary>Deletes one bounded batch of old snapshots of a conversation, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// <para>
    /// A snapshot is deleted when it was recorded before the cutoff, at least
    /// <paramref name="keepNewest"/> snapshots of its agent session were recorded after it, and the
    /// caller doesn't name it. A batch takes the oldest snapshots first, across all agents and agent
    /// sessions of the conversation. A cutoff in the future is not refused.
    /// </para>
    /// <para>
    /// Name every snapshot that a session can still continue from: <see cref="ReadSnapshotIds"/> reads
    /// them from a serialized session or a workflow checkpoint. A turn that failed can have left newer
    /// snapshots than the one that its session continues from, so that one need not be among the
    /// newest. A session whose snapshot was deleted can't run any more.
    /// </para>
    /// <para>
    /// A workflow that is hosted as an agent and has a checkpoint store of its own keeps only a
    /// reference to a checkpoint in its session. <see cref="ReadSnapshotIds"/> finds nothing there: read
    /// the snapshots from that checkpoint, or this call deletes them without an error.
    /// </para>
    /// <para>
    /// Hold the lock or the lease that serializes the turns of the conversation, from reading what is
    /// current until the commit. Read it from a view taken after the lock was obtained: on PostgreSQL, a
    /// transaction at RepeatableRead or Serializable that waited for the lock still sees what was
    /// current before. Use ReadCommitted, or take the lock before the transaction begins.
    /// </para>
    /// <para>
    /// The caller commits; deletion takes effect then. Commit each batch and repeat while the batch is
    /// full. The call reads the keys and times of the conversation's snapshots, without the messages, and
    /// then deletes with one statement that goes around the change tracker and the save guard: database
    /// grants and row security decide what it may delete, and snapshots that the context tracks stay
    /// tracked. It waits for a row that another transaction holds.
    /// </para>
    /// </remarks>
    /// <param name="database">The caller's context, whose model maps the history snapshots.</param>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the job may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the job may use.
    /// </param>
    /// <param name="currentIds">
    /// The IDs of the snapshots to keep whatever their age. Empty when nothing continues from a
    /// snapshot of the conversation.
    /// </param>
    /// <param name="keepNewest">How many of the newest snapshots of each agent session stay, at least
    /// 1.</param>
    /// <param name="recordedBefore">Deletes snapshots recorded before this instant.</param>
    /// <param name="batchSize">The most snapshots to delete, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The number of snapshots deleted in the transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> or
    /// <paramref name="currentIds"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="keepNewest"/> is below 1, or <paramref name="batchSize"/> is not from 1 to 1000.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, its
    /// transaction reads uncommitted snapshots, an ambient transaction is current, or the context's
    /// model does not map the history snapshots; nothing is deleted.</exception>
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
        IReadOnlyCollection<string> currentIds,
        int keepNewest,
        DateTimeOffset recordedBefore,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));
        PartitionedRecords.RequireKey(conversationKey, nameof(conversationKey));
        ArgumentNullException.ThrowIfNull(currentIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(keepNewest, 1);
        if (batchSize is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        RequireTransaction(database);

        var snapshots = database
            .Set<AgentHistorySnapshot>()
            .Where(x => x.PartitionKey == partitionKey && x.ConversationKey == conversationKey);
        var stored = await CallerCancellation.AwaitAndTranslateAsync(
            snapshots
                .Select(x => new
                {
                    x.AgentKey,
                    x.SessionKey,
                    x.Id,
                    x.RecordedAt,
                })
                .ToArrayAsync(cancellationToken),
            cancellationToken
        );

        // SQL Server's default collation finds a snapshot by an ID in another case too.
        var current = currentIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Of snapshots with the time of the last one to keep, none counts as the older.
        string[] removed =
        [
            .. stored
                .GroupBy(x => (x.AgentKey, x.SessionKey))
                .Where(session => session.Count() > keepNewest)
                .SelectMany(session =>
                {
                    var oldestKept = session
                        .OrderByDescending(x => x.RecordedAt)
                        .ElementAt(keepNewest - 1)
                        .RecordedAt;
                    return session.Where(x => x.RecordedAt < oldestKept);
                })
                .Where(x => x.RecordedAt < recordedBefore && !current.Contains(x.Id))
                .OrderBy(x => x.RecordedAt)
                .Take(batchSize)
                .Select(x => x.Id),
        ];
        if (removed.Length == 0)
            return 0;

        return await CallerCancellation.AwaitAndTranslateAsync(
            snapshots.Where(x => removed.Contains(x.Id)).ExecuteDeleteAsync(cancellationToken),
            cancellationToken
        );
    }

    /// <summary>Returns the IDs of the snapshots that a serialized agent session or a workflow
    /// checkpoint names itself.</summary>
    /// <remarks>
    /// <para>
    /// It finds the state that <see cref="EfChatHistoryProvider{TContext}"/> keeps in an agent session,
    /// for every agent key and at any depth of the JSON. It reads no database and doesn't check whether
    /// the snapshots exist.
    /// </para>
    /// <para>
    /// It doesn't follow a reference to a checkpoint. The session of a workflow that is hosted as an
    /// agent and has a checkpoint store of its own holds only such a reference, and so does the
    /// checkpoint of an outer workflow with that agent. The snapshots behind it are missing in the
    /// result, without an error: read them from the checkpoint that it refers to.
    /// </para>
    /// </remarks>
    /// <param name="state">The session as <c>AIAgent.SerializeSessionAsync</c> returned it, or the
    /// checkpoint as its store returned it.</param>
    /// <returns>The IDs, each once. Empty when the state names no snapshot itself, which doesn't mean
    /// that it needs none.</returns>
    /// <exception cref="ArgumentException"><paramref name="state"/> is undefined.</exception>
    public static IReadOnlyList<string> ReadSnapshotIds(JsonElement state)
    {
        if (state.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("A defined state is required.", nameof(state));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        Collect(state, ids);
        return [.. ids];
    }

    private static void Collect(JsonElement value, HashSet<string> ids)
    {
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                Collect(item, ids);

        if (value.ValueKind != JsonValueKind.Object)
            return;

        foreach (var property in value.EnumerateObject())
            if (
                property.Name.StartsWith(StateKeyPrefix, StringComparison.Ordinal)
                && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.TryGetProperty("head", out var head)
                && head.ValueKind == JsonValueKind.String
            )
                ids.Add(head.GetString()!);
            else
                Collect(property.Value, ids);
    }

    private static void RequireTransaction(DbContext database)
    {
        var transaction = CallerTransaction.FindOpen(database);
        if (transaction is null || Transaction.Current is not null)
            throw new InvalidOperationException(
                "A history removal requires the caller's open transaction without an ambient transaction."
            );

        // It would count a snapshot that can still roll back among the newest, and delete one that is
        // committed.
        if (transaction.GetDbTransaction().IsolationLevel == IsolationLevel.ReadUncommitted)
            throw new InvalidOperationException(
                "A history removal requires a transaction that reads only committed snapshots."
            );
    }
}
