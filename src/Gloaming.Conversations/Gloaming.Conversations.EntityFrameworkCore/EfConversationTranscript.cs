using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;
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
    private const int DefaultPageSize = 100;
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
    /// Creates the context each append saves its entry in, so the caller's own pending changes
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
    /// A key is null, blank or longer than 200 characters, contains a character below U+0020 or an
    /// unpaired surrogate, or ends in a space.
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
        int maxCount = DefaultPageSize,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterSequence);
        if (maxCount is < 1 or > MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(maxCount));

        RequireReadable();

        return await CallerCancellation.AwaitAndTranslateAsync(
            PageAfter(afterSequence, maxCount).ToArrayAsync(cancellationToken),
            cancellationToken
        );
    }

    /// <summary>Reads the newest entries that precede a sequence number, oldest first.</summary>
    /// <remarks>
    /// To page backwards, pass the sequence of the first entry of the page that you read last. An
    /// entry that is appended meanwhile changes no earlier page.
    /// </remarks>
    /// <param name="beforeSequence">
    /// Only entries with a lower sequence are returned; null starts at the end of the conversation.
    /// </param>
    /// <param name="maxCount">The most entries to return, from 1 to 1000.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The entries, not tracked by the context; empty when none precedes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="beforeSequence"/> is below 1, or <paramref name="maxCount"/> is not from 1 to
    /// 1000.
    /// </exception>
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the read completed. The exception of EF or the driver, if
    /// there was one, is the inner exception. SQLite doesn't interrupt a wait for a lock: there the
    /// call ends only when the lock is released or the command timeout passes.
    /// </exception>
    public async Task<IReadOnlyList<ConversationEntry>> ReadBeforeAsync(
        long? beforeSequence = null,
        int maxCount = DefaultPageSize,
        CancellationToken cancellationToken = default
    )
    {
        if (beforeSequence < 1)
            throw new ArgumentOutOfRangeException(nameof(beforeSequence));
        if (maxCount is < 1 or > MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(maxCount));

        RequireReadable();

        var preceding = beforeSequence is { } before
            ? Query.Where(x => x.Sequence < before)
            : Query;
        var page = await CallerCancellation.AwaitAndTranslateAsync(
            preceding
                .OrderByDescending(x => x.Sequence)
                .Take(maxCount)
                .ToArrayAsync(cancellationToken),
            cancellationToken
        );
        Array.Reverse(page);
        return page;
    }

    /// <summary>Reads every entry of the conversation, oldest first, one page at a time.</summary>
    /// <remarks>
    /// <para>
    /// Nothing is read until the stream is enumerated, and each enumeration starts at the first
    /// entry. Each page is a query of its own for at most 100 entries, and no reader stays open
    /// between two entries, so the context can be used while an entry is handled. The stream holds
    /// one page in memory. Collecting a long conversation gives up that bound.
    /// </para>
    /// <para>
    /// The stream is no snapshot. It ends when a query finds no further entry, so it also returns
    /// an entry that is committed while it runs. Entries that are deleted while it runs can be
    /// missing. For a snapshot, enumerate in a transaction with an isolation level that gives one.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Cancels the enumeration, as does the token that
    /// <c>WithCancellation</c> gives to it.</param>
    /// <returns>The entries, not tracked by the context; none when the conversation is
    /// empty.</returns>
    /// <exception cref="InvalidOperationException">Thrown by the enumeration, before a page is read:
    /// the context's transaction was ended underneath EF.</exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown by the enumeration, with the token that was cancelled before it reached the end. The
    /// exception of EF or the driver, if there was one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there the enumeration ends only when the lock is released or the
    /// command timeout passes.
    /// </exception>
    public IAsyncEnumerable<ConversationEntry> ReadAllAsync(
        CancellationToken cancellationToken = default
    ) => ReadPagesAsync(cancellationToken);

    // Takes the two tokens apart. With the attribute on the public method's own token, the compiler
    // would combine them into one that the caller doesn't have, and a cancellation would name that.
    private async IAsyncEnumerable<ConversationEntry> ReadPagesAsync(
        CancellationToken call,
        [EnumeratorCancellation] CancellationToken enumeration = default
    )
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(call, enumeration);
        long last = 0;
        while (true)
        {
            RequireReadable();

            var page = await CallerCancellation.AwaitAndTranslateAsync(
                CallerCancellation.AwaitAndTranslateAsync(
                    PageAfter(last, DefaultPageSize).ToArrayAsync(either.Token),
                    call
                ),
                enumeration
            );
            // A page that is not full doesn't end the stream: an entry can follow by now.
            if (page.Length == 0)
                yield break;

            foreach (var entry in page)
            {
                call.ThrowIfCancellationRequested();
                enumeration.ThrowIfCancellationRequested();

                yield return entry;
            }

            last = page[^1].Sequence;
        }
    }

    private void RequireReadable() =>
        CallerTransaction.RequireOpenOrNone(_database, "A transcript read");

    private IQueryable<ConversationEntry> PageAfter(long sequence, int maxCount) =>
        Query.Where(x => x.Sequence > sequence).OrderBy(x => x.Sequence).Take(maxCount);

    /// <summary>
    /// Saves one entry after the last one, in the caller's transaction and without committing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Saves only the entry, and with it the head of the conversation when the model maps the heads:
    /// the caller's pending changes stay pending. The returned entry is not tracked by the caller's
    /// context: attach it before relating an entity of your own to it. Of the payload, only its size
    /// and its UTF-8 encoding are checked, and its text is stored as given. A caller that needs the
    /// other limits of <see cref="JsonAdmission.Admit"/>, such as depth, applies them first.
    /// </para>
    /// <para>
    /// With the heads mapped by
    /// <see cref="ConversationTranscriptModelBuilderExtensions.ConfigureConversationHeads"/>, an
    /// append takes the higher of the head and the last stored sequence, plus one. It is refused when
    /// another append has changed the head since it was read, or since the transaction's older view of
    /// it. So no sequence is used twice, also after entries were removed, when the caller rolls back the
    /// transaction of a refused append. Without the heads, an append takes the last stored sequence plus
    /// one, and only the unique index refuses a used one, while its entry is stored.
    /// </para>
    /// <para>
    /// Every context that appends to the transcript, those of the context factory included, has to
    /// map the same table of heads and keep its concurrency token. Neither a query filter nor a row
    /// security policy may hide the head or the highest stored entry of the conversation from it,
    /// also when that entry is old and the application's own screens hide it: with a head that is
    /// missing or behind, the append would take a used sequence. The login needs <c>SELECT</c>,
    /// <c>INSERT</c> and <c>UPDATE</c> on the table of heads. Apply the migration and grant the
    /// rights before a host with the mapping appends. An append without the mapping leaves the head
    /// behind, so pause all appends once after the last such host stopped, before entries are
    /// removed (<see cref="ConversationTranscriptRetention.DeleteBatchAsync"/>).
    /// </para>
    /// <para>
    /// After the application has deleted all entries of a conversation, an append continues from the
    /// head if it was kept, and starts at 1 if it was deleted too. A kept head counts only what appends
    /// with the heads mapped have stored in it.
    /// </para>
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
    /// partition; nothing is saved. EF also wraps a <see cref="DbUpdateException"/> in this type when its
    /// provider takes the failure for a transient one, as on SQL Server for a concurrent append that a
    /// <c>Snapshot</c> transaction meets.</exception>
    /// <exception cref="JsonException">The payload's JSON text is longer than the store's budget or
    /// contains invalid UTF-8; refused before any query.</exception>
    /// <exception cref="DbUpdateException">The database refused the save, for example because the ID
    /// is already used in the conversation or a concurrent append took the sequence. With the heads
    /// mapped, a concurrent append is often reported as the derived
    /// <see cref="DbUpdateConcurrencyException"/>. Roll the transaction back: where EF makes no
    /// savepoint, the entry can already be written in it.</exception>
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

        bool keepsHead = _database.Model.FindEntityType(typeof(ConversationHead)) is not null;
        var (head, sequence) = keepsHead
            ? await ReadHeadAsync(cancellationToken)
            : (null, await ReadLastSequenceAsync(cancellationToken));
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

        // Saving on the caller's context would also save whatever else it tracks. The transaction
        // found above is passed on, so that the append cannot be saved outside it.
        await using var own = await CallerTransaction.CreateContextAsync(
            _contexts,
            transaction.GetDbTransaction(),
            cancellationToken
        );
        own.Add(entry);
        if (keepsHead)
            SetHead(own, head, entry.Sequence);

        await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);

        return entry;

        // The save is virtual, and an override can throw before it returns its task.
        async Task<int> SaveAsync() => await own.SaveChangesAsync(cancellationToken);
    }

    private async Task<long> ReadLastSequenceAsync(CancellationToken cancellationToken) =>
        await CallerCancellation.AwaitAndTranslateAsync(
            Query.Select(x => (long?)x.Sequence).MaxAsync(cancellationToken),
            cancellationToken
        ) ?? 0;

    // The stored head, or null without one, and the highest sequence used so far. An entry is above
    // the head when a host appended it that doesn't map the heads.
    private async Task<(long? Head, long Last)> ReadHeadAsync(CancellationToken cancellationToken)
    {
        var entries = Query;
        var stored = await CallerCancellation.AwaitAndTranslateAsync(
            _database
                .Set<ConversationHead>()
                .AsNoTracking()
                .Where(x =>
                    x.PartitionKey == _partitionKey && x.ConversationKey == _conversationKey
                )
                .Select(x => new
                {
                    x.LastSequence,
                    LastEntry = entries.Max(entry => (long?)entry.Sequence),
                })
                .SingleOrDefaultAsync(cancellationToken),
            cancellationToken
        );
        return stored is null
            ? (null, await ReadLastSequenceAsync(cancellationToken))
            : (stored.LastSequence, Math.Max(stored.LastSequence, stored.LastEntry ?? 0));
    }

    // The update names the head that was read, and the insert meets the primary key. So the save
    // fails when another append has committed since, also one that the transaction can't see.
    private void SetHead(TContext own, long? read, long sequence)
    {
        var head = new ConversationHead
        {
            PartitionKey = _partitionKey,
            ConversationKey = _conversationKey,
            LastSequence = read ?? sequence,
        };
        if (read is null)
            own.Add(head);
        else
            own.Attach(head).Property(x => x.LastSequence).CurrentValue = sequence;
    }
}
