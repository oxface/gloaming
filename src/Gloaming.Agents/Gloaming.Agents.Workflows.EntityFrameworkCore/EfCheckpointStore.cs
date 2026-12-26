using System.Runtime.InteropServices;
using System.Text.Json;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Agents.Workflows.EntityFrameworkCore;

/// <summary>Native immutable JSON checkpoints saved on the caller's connection, in its current transaction when it has one, for serialized conversation writes.</summary>
public sealed class EfCheckpointStore<TContext> : ICheckpointStore<JsonElement>
    where TContext : DbContext
{
    private readonly TContext _database;
    private readonly IDbContextFactory<TContext> _contexts;
    private readonly string _partitionKey;
    private readonly string _conversationKey;
    private readonly CancellationToken _cancellationToken;
    private readonly int _maxCheckpointBytes;

    /// <summary>Binds one operation's context, trusted scope and cancellation to MAF's tokenless store interface.</summary>
    /// <param name="database">The caller-owned context the store reads through; a write uses its connection and current transaction.</param>
    /// <param name="contexts">
    /// Creates the context each write saves its one row in, so the caller's own pending changes stay
    /// pending. Its contexts must admit the same partition as <paramref name="database"/>. A pooled
    /// factory is refused.
    /// </param>
    /// <param name="partitionKey">The trusted opaque partition key.</param>
    /// <param name="conversationKey">The trusted opaque conversation key.</param>
    /// <param name="maxCheckpointBytes">
    /// The largest UTF-8 byte length of one checkpoint's JSON text. A larger checkpoint is
    /// refused with <see cref="AgentCheckpointTooLargeException"/> before it is staged.
    /// Defaults to 8 MiB.
    /// </param>
    /// <param name="cancellationToken">Cancels this operation's store calls.</param>
    public EfCheckpointStore(
        TContext database,
        IDbContextFactory<TContext> contexts,
        string partitionKey,
        string conversationKey,
        int maxCheckpointBytes = 8 * 1024 * 1024,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(contexts);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));
        PartitionedRecords.RequireKey(conversationKey, nameof(conversationKey));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCheckpointBytes);

        _database = database;
        _contexts = contexts;
        _partitionKey = partitionKey;
        _conversationKey = conversationKey;
        _cancellationToken = cancellationToken;
        _maxCheckpointBytes = maxCheckpointBytes;
    }

    private IQueryable<AgentCheckpoint> Query =>
        _database
            .Set<AgentCheckpoint>()
            .AsNoTracking()
            .Where(x => x.PartitionKey == _partitionKey && x.ConversationKey == _conversationKey);

    private IQueryable<AgentCheckpoint> Selected(string sessionId, CheckpointInfo key) =>
        key.SessionId == sessionId
            ? Query.Where(x => x.SessionId == sessionId && x.CheckpointId == key.CheckpointId)
            : throw new KeyNotFoundException("The checkpoint is unavailable in this session.");

    // A call may run without a transaction, but not outside the one the caller believes it is in.
    private void RequireOpenTransactionOrNone(string operation)
    {
        if (
            _database.Database.CurrentTransaction is not null
            && CallerTransaction.FindOpen(_database) is null
        )
            throw new InvalidOperationException(
                $"{operation} require the caller's transaction to be open, or none."
            );
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">The store's token was cancelled before the read
    /// completed. The exception of EF or the driver, if there was one, is the inner exception. SQLite
    /// doesn't interrupt a wait for a lock: there the call ends only when the lock is released or the
    /// command timeout passes.</exception>
    public async ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
        string sessionId,
        CheckpointInfo? withParent = null
    )
    {
        PartitionedRecords.RequireKey(sessionId, nameof(sessionId));
        if (withParent is not null && withParent.SessionId != sessionId)
            throw new ArgumentException("Parent belongs to another session.", nameof(withParent));

        RequireOpenTransactionOrNone("Checkpoint reads");

        var ids = await CallerCancellation.AwaitAndTranslateAsync(
            Query
                .Where(x =>
                    x.SessionId == sessionId
                    && (withParent == null || x.ParentId == withParent.CheckpointId)
                )
                .OrderBy(x => x.Sequence)
                .Select(x => x.CheckpointId)
                .ToArrayAsync(_cancellationToken),
            _cancellationToken
        );
        return ids.Select(id => new CheckpointInfo(sessionId, id)).ToArray();
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF, the store's context factory pools its contexts, or the save guard refused the record, as
    /// for another partition; nothing is saved.</exception>
    /// <exception cref="OperationCanceledException">The store's token was cancelled before the write
    /// completed. The exception of EF or the driver, if there was one, is the inner exception, and so is
    /// a refusal of the save guard after the cancellation. SQLite doesn't interrupt a wait for a lock:
    /// there the call ends only when the lock is released or the command timeout passes.</exception>
    public async ValueTask<CheckpointInfo> CreateCheckpointAsync(
        string sessionId,
        JsonElement value,
        CheckpointInfo? parent = null
    )
    {
        PartitionedRecords.RequireKey(sessionId, nameof(sessionId));
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("A defined checkpoint payload is required.", nameof(value));

        RequireOpenTransactionOrNone("Checkpoint writes");

        // Measure the stored text before staging so a refusal leaves nothing tracked or saved.
        // Read the text first: it refuses invalid UTF-8, whatever the payload's size.
        string payload = value.GetRawText();
        var bytes = JsonMarshal.GetRawUtf8Value(value).Length;
        if (bytes > _maxCheckpointBytes)
            throw new AgentCheckpointTooLargeException(bytes, _maxCheckpointBytes);

        // Admit only documents the retained reader can restore, including when MAF was
        // configured with a larger serializer depth. Preserve the original text and ordering.
        using var validated = JsonDocument.Parse(payload);

        if (
            parent is not null
            && !await CallerCancellation.AwaitAndTranslateAsync(
                Selected(sessionId, parent).AnyAsync(_cancellationToken),
                _cancellationToken
            )
        )
            throw new KeyNotFoundException("The checkpoint is unavailable in this scope.");

        var sequence = await CallerCancellation.AwaitAndTranslateAsync(
            Query
                .Where(x => x.SessionId == sessionId)
                .Select(x => (long?)x.Sequence)
                .MaxAsync(_cancellationToken),
            _cancellationToken
        ) ?? 0;
        var id = Guid.NewGuid().ToString("N");

        // Saving on the caller's context would also save whatever else it tracks.
        await using var own = await _contexts.CreateDbContextAsync(_cancellationToken);
        // A pooled context would carry the caller's connection to its next user.
        if (own.ContextId.Lease != 0)
            throw new InvalidOperationException(
                "Give the store a context factory without pooling."
            );

        own.Database.SetDbConnection(_database.Database.GetDbConnection());
        if (_database.Database.CurrentTransaction is { } transaction)
            await own.Database.UseTransactionAsync(
                transaction.GetDbTransaction(),
                _cancellationToken
            );

        own.Add(
            new AgentCheckpoint
            {
                PartitionKey = _partitionKey,
                ConversationKey = _conversationKey,
                SessionId = sessionId,
                CheckpointId = id,
                ParentId = parent?.CheckpointId,
                Sequence = checked(sequence + 1),
                Payload = payload,
            }
        );
        await CallerCancellation.AwaitAndTranslateAsync(
            own.SaveChangesAsync(_cancellationToken),
            _cancellationToken
        );

        return new(sessionId, id);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="InvalidDataException">The stored checkpoint can no longer be read as JSON;
    /// the inner exception can quote a fragment of it.</exception>
    /// <exception cref="OperationCanceledException">The store's token was cancelled before the read
    /// completed. The exception of EF or the driver, if there was one, is the inner exception. SQLite
    /// doesn't interrupt a wait for a lock: there the call ends only when the lock is released or the
    /// command timeout passes.</exception>
    public async ValueTask<JsonElement> RetrieveCheckpointAsync(
        string sessionId,
        CheckpointInfo key
    )
    {
        PartitionedRecords.RequireKey(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(key);

        RequireOpenTransactionOrNone("Checkpoint reads");

        var payload = await CallerCancellation.AwaitAndTranslateAsync(
            Selected(sessionId, key)
                .Select(x => x.Payload)
                .SingleOrDefaultAsync(_cancellationToken),
            _cancellationToken
        ) ?? throw new KeyNotFoundException("The checkpoint is unavailable in this scope.");
        try
        {
            return JsonElement.Parse(payload);
        }
        // Text with half a surrogate pair, which SQL Server can store, is an ArgumentException.
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new InvalidDataException(
                $"The stored checkpoint {key.CheckpointId} cannot be read.",
                error
            );
        }
    }
}
