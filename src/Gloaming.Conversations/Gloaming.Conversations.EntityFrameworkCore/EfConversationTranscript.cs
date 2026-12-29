using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Appends to and reads the ordered entries of one conversation.</summary>
/// <remarks>
/// The entries are what a user sees; they are independent of the history an agent works from. The
/// caller serializes the writes to one conversation.
/// </remarks>
/// <typeparam name="TContext">The context whose model maps the transcript.</typeparam>
public sealed class EfConversationTranscript<TContext>
    where TContext : DbContext
{
    private const int MaxPageSize = 1000;

    private readonly TContext _database;
    private readonly IDbContextFactory<TContext> _contexts;
    private readonly string _partitionKey;
    private readonly string _conversationKey;
    private readonly int _maxPayloadBytes;

    /// <summary>Creates the store of one conversation in one partition.</summary>
    /// <param name="database">The caller-owned context the store reads through; an append uses its
    /// connection and current transaction.</param>
    /// <param name="contexts">
    /// Creates the context each append saves its one entry in, so the caller's own pending changes
    /// stay pending. Its contexts must be set to the same partition as <paramref name="database"/>.
    /// A pooled factory is refused.
    /// </param>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="maxPayloadBytes">
    /// The largest UTF-8 byte length of one entry's JSON text. An append with a larger payload is
    /// refused with <see cref="JsonException"/> before it queries or saves anything. Defaults to
    /// 1 MiB.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="database"/> or <paramref name="contexts"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxPayloadBytes"/> is not positive.
    /// </exception>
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

    /// <summary>Reads the entries that follow a sequence number, oldest first.</summary>
    /// <param name="afterSequence">
    /// Only entries with a higher sequence are returned; 0 starts at the first.
    /// </param>
    /// <param name="maxCount">The most entries to return, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The entries, not tracked by the context; empty when none follows.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="afterSequence"/> is negative, or <paramref name="maxCount"/> is not from 1
    /// to 1000.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the read completed. The exception of EF or the driver, if
    /// there was one, is the inner exception. SQLite doesn't interrupt a wait for a lock: there the
    /// call ends only when the lock is released or the command timeout passes.
    /// </exception>
    public async Task<IReadOnlyList<ConversationEntry>> ReadAsync(
        long afterSequence = 0,
        int maxCount = 100,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        if (maxCount is < 1 or > MaxPageSize)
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

    /// <summary>
    /// Saves one entry after the last one, in the caller's transaction and without committing.
    /// </summary>
    /// <remarks>
    /// Saves only the entry: the caller's pending changes stay pending. The returned entry is not
    /// tracked by the caller's context: attach it before relating an entity of your own to it. Of
    /// the payload, only its size and its UTF-8 encoding are checked, and its text is stored as
    /// given. A caller that needs the other limits of <see cref="JsonAdmission.Admit"/>, such as
    /// depth, applies them first.
    /// </remarks>
    /// <param name="id">The entry's ID, unique within the conversation.</param>
    /// <param name="type">
    /// The consumer's name for the kind of payload, at most 100 characters.
    /// </param>
    /// <param name="schemaVersion">The consumer's version of the payload's shape, from 1.</param>
    /// <param name="payload">The entry's content, as the consumer serialized it.</param>
    /// <param name="occurredAt">When the entry happened; stored in UTC.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The stored entry, with its sequence.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="id"/> is empty, <paramref name="type"/> is blank or longer than 100
    /// characters, or <paramref name="payload"/> is undefined.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="schemaVersion"/> is not positive.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context has no open transaction, the store's
    /// context factory pools its contexts, or the save guard refused the record, as for another
    /// partition; nothing is saved.</exception>
    /// <exception cref="JsonException">The payload's JSON text is longer than the store's budget or
    /// contains invalid UTF-8; refused before any query.</exception>
    /// <exception cref="DbUpdateException">The database refused the insert, for example because the
    /// ID is already used in the conversation or a concurrent append took the sequence.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled, and the append then failed: in EF or the driver, by a refusal of
    /// the save guard, or because the context factory ended with a cancellation of another token or
    /// an exception that has a <see cref="System.Data.Common.DbException"/> in its chain. That
    /// exception is the inner one. Any other failure of the factory is thrown as it is, and an
    /// append that completes throws nothing. Roll the transaction back: the entry can already be
    /// written in it. SQLite doesn't interrupt a wait for a lock: there the call ends only when the
    /// lock is released or the command timeout passes.
    /// </exception>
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
        if (type.Length > ConversationEntry.MaxTypeLength)
            throw new ArgumentException("An entry type has at most 100 characters.", nameof(type));

        if (payload.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("A defined JSON payload is required.", nameof(payload));

        JsonAdmission.AdmitSize(payload, "transcript payload", _maxPayloadBytes);
        // The parser that produced the value does not validate UTF-8 inside strings or names.
        if (!Utf8.IsValid(JsonMarshal.GetRawUtf8Value(payload)))
            throw new JsonException("The transcript payload contains invalid UTF-8.");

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
        await using var own = await DatabaseCancellation.AwaitAndTranslateAsync(
            CreateContextAsync(),
            cancellationToken
        );
        // A pooled context would carry the caller's connection to its next user.
        if (own.ContextId.Lease != 0)
            throw new InvalidOperationException(
                "Give the store a context factory without pooling."
            );

        own.Database.SetDbConnection(_database.Database.GetDbConnection());
        await CallerCancellation.AwaitAndTranslateAsync(
            own.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken),
            cancellationToken
        );
        own.Add(entry);
        await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);

        return entry;

        async Task<TContext> CreateContextAsync() =>
            await _contexts.CreateDbContextAsync(cancellationToken);

        // The save is virtual, and an override can throw before it returns its task.
        async Task<int> SaveAsync() => await own.SaveChangesAsync(cancellationToken);
    }
}
