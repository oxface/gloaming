using System.Text.Json;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Ordered visible entries independent of agent working context. Requires serialized conversation writes.</summary>
public sealed class EfConversationTranscript<TContext>
    where TContext : DbContext
{
    private readonly TContext _database;
    private readonly IDbContextFactory<TContext> _contexts;
    private readonly string _partitionKey;
    private readonly string _conversationKey;
    private readonly int _maxPayloadBytes;

    /// <summary>Binds the store to one admitted consumer scope and native context.</summary>
    /// <param name="database">The caller-owned context the store reads through; an append uses its connection and current transaction.</param>
    /// <param name="contexts">
    /// Creates the context each append saves its one entry in, so the caller's own pending changes stay
    /// pending. Its contexts must admit the same partition as <paramref name="database"/>. A pooled
    /// factory is refused.
    /// </param>
    /// <param name="partitionKey">The trusted opaque partition key.</param>
    /// <param name="conversationKey">The trusted opaque conversation key.</param>
    /// <param name="maxPayloadBytes">
    /// The largest UTF-8 byte length of one entry's JSON text. An append with a larger payload is
    /// refused with <see cref="JsonException"/> before it queries or saves anything. Defaults to
    /// 1 MiB.
    /// </param>
    public EfConversationTranscript(
        TContext database,
        IDbContextFactory<TContext> contexts,
        string partitionKey,
        string conversationKey,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(contexts);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));
        PartitionedRecords.RequireKey(conversationKey, nameof(conversationKey));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _database = database;
        _contexts = contexts;
        _partitionKey = partitionKey;
        _conversationKey = conversationKey;
        _maxPayloadBytes = maxPayloadBytes;
    }

    private IQueryable<ConversationEntry> Query =>
        _database
            .Set<ConversationEntry>()
            .AsNoTracking()
            .Where(x => x.PartitionKey == _partitionKey && x.ConversationKey == _conversationKey);

    /// <summary>Reads a bounded oldest-first page after an exclusive sequence cursor.</summary>
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read completed.
    /// The exception of EF or the driver, if there was one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there the call ends only when the lock is released or the command
    /// timeout passes.</exception>
    public async Task<IReadOnlyList<ConversationEntry>> ReadAsync(
        long afterSequence = 0,
        int maxCount = 100,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        if (maxCount is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(maxCount));

        // A read may run without a transaction, but not outside the one the caller believes it is in.
        if (
            _database.Database.CurrentTransaction is not null
            && CallerTransaction.FindOpen(_database) is null
        )
            throw new InvalidOperationException(
                "Transcript reads require the caller's transaction to be open, or none."
            );

        return await CallerCancellation.AwaitAndTranslateAsync(
            Query
                .Where(x => x.Sequence > afterSequence)
                .OrderBy(x => x.Sequence)
                .Take(maxCount)
                .ToArrayAsync(cancellationToken),
            cancellationToken
        );
    }

    /// <summary>Appends consumer-serialized payload with explicit identity/version and the occurrence time converted to UTC. Saves only the entry, in the caller's transaction, without committing.</summary>
    /// <remarks>The returned entry is not tracked by the caller's context: attach it before relating an entity of your own to it.</remarks>
    /// <exception cref="InvalidOperationException">The context has no open transaction, the store's
    /// context factory pools its contexts, or the save guard refused the record, as for another
    /// partition; nothing is saved.</exception>
    /// <exception cref="JsonException">The payload's JSON text is longer than the store's budget;
    /// refused before any query.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the append completed.
    /// The exception of EF or the driver, if there was one, is the inner exception, and so is a refusal
    /// of the save guard after the cancellation. SQLite doesn't interrupt a wait for a lock: there the
    /// call ends only when the lock is released or the command timeout passes.</exception>
    public async Task<ConversationEntry> AppendAsync(
        Guid id,
        string type,
        int schemaVersion,
        JsonElement payload,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken = default
    )
    {
        if (id == Guid.Empty)
            throw new ArgumentException("An entry ID is required.", nameof(id));

        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        if (type.Length > 100)
            throw new ArgumentException("An entry type has at most 100 characters.", nameof(type));

        if (payload.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("A defined JSON payload is required.", nameof(payload));

        JsonAdmission.AdmitSize(payload, "transcript payload", _maxPayloadBytes);

        var transaction = CallerTransaction.FindOpen(_database)
            ?? throw new InvalidOperationException(
                "A transcript append requires the caller's open transaction."
            );

        var sequence = await CallerCancellation.AwaitAndTranslateAsync(
            Query.Select(x => (long?)x.Sequence).MaxAsync(cancellationToken),
            cancellationToken
        ) ?? 0;
        var entry = new ConversationEntry
        {
            PartitionKey = _partitionKey,
            ConversationKey = _conversationKey,
            Id = id,
            Sequence = checked(sequence + 1),
            Type = type,
            SchemaVersion = schemaVersion,
            Payload = payload.GetRawText(),
            OccurredAt = occurredAt.ToUniversalTime(),
        };

        // Saving on the caller's context would also save whatever else it tracks.
        await using var own = await _contexts.CreateDbContextAsync(cancellationToken);
        // A pooled context would carry the caller's connection to its next user.
        if (own.ContextId.Lease != 0)
            throw new InvalidOperationException(
                "Give the store a context factory without pooling."
            );

        own.Database.SetDbConnection(_database.Database.GetDbConnection());
        await own.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
        own.Add(entry);
        await CallerCancellation.AwaitAndTranslateAsync(
            own.SaveChangesAsync(cancellationToken),
            cancellationToken
        );

        return entry;
    }
}
