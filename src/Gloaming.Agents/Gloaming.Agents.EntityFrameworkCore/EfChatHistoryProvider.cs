using System.Text;
using System.Text.Json;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>
/// A Microsoft Agent Framework chat history provider that stores each new history as an immutable
/// snapshot through EF Core.
/// </summary>
/// <remarks>
/// The session state refers to one snapshot, so a session restored from an earlier serialized
/// state reads the history it had then.
/// </remarks>
/// <typeparam name="TContext">The context whose model maps the history snapshots.</typeparam>
public sealed class EfChatHistoryProvider<TContext> : ChatHistoryProvider
    where TContext : DbContext
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    private readonly TContext _database;
    private readonly IDbContextFactory<TContext> _contexts;
    private readonly string _partitionKey;
    private readonly string _conversationKey;
    private readonly string _agentKey;
    private readonly IChatReducer? _reducer;
    private readonly int _maxSnapshotBytes;
    private readonly JsonSerializerOptions _json;
    private readonly ProviderSessionState<HistoryState> _state;

    /// <summary>Creates a provider for one agent in one conversation.</summary>
    /// <remarks>
    /// The keys grant no authority. The caller serializes the turns of one conversation.
    /// </remarks>
    /// <param name="database">The caller-owned context the store reads through; a write uses its
    /// connection and current transaction.</param>
    /// <param name="contexts">
    /// Creates the context each write saves its one row in, so the caller's own pending changes
    /// stay pending. Its contexts must be set to the same partition as <paramref name="database"/>.
    /// A pooled factory is refused.
    /// </param>
    /// <param name="partitionKey">
    /// The partition's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="conversationKey">
    /// The conversation's key, which the caller has checked the request may use.
    /// </param>
    /// <param name="agentKey">
    /// The agent's key, which also names its state in the agent session.
    /// </param>
    /// <param name="reducer">
    /// An optional <see cref="IChatReducer"/> applied to each new snapshot before it is measured.
    /// </param>
    /// <param name="serializerOptions">
    /// Optional serializer options for the messages, copied and frozen; the Microsoft Agent
    /// Framework's defaults when null.
    /// </param>
    /// <param name="maxSnapshotBytes">
    /// The largest UTF-8 byte length of one snapshot's serialized messages, measured after
    /// reduction. A larger snapshot is refused with
    /// <see cref="AgentHistorySnapshotTooLargeException"/> before it is staged. Defaults to 8 MiB.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="database"/> or <paramref name="contexts"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A key is null, blank or longer than 200 characters.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxSnapshotBytes"/> is not positive.
    /// </exception>
    public EfChatHistoryProvider(
        TContext database,
        IDbContextFactory<TContext> contexts,
        string partitionKey,
        string conversationKey,
        string agentKey,
        IChatReducer? reducer = null,
        JsonSerializerOptions? serializerOptions = null,
        int maxSnapshotBytes = 8 * 1024 * 1024
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(contexts);
        PartitionedRecords.RequireKey(partitionKey, nameof(partitionKey));
        PartitionedRecords.RequireKey(conversationKey, nameof(conversationKey));
        PartitionedRecords.RequireKey(agentKey, nameof(agentKey));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSnapshotBytes);

        _database = database;
        _contexts = contexts;
        _partitionKey = partitionKey;
        _conversationKey = conversationKey;
        _agentKey = agentKey;
        _reducer = reducer;
        _maxSnapshotBytes = maxSnapshotBytes;
        _json = new(serializerOptions ?? AgentAbstractionsJsonUtilities.DefaultOptions);
        _json.MakeReadOnly(populateMissingResolver: true);
        _state = new(_ => new HistoryState(), "gloaming:history:" + agentKey);
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [_state.StateKey];

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF, or the snapshot that the session references does not exist in this scope.</exception>
    /// <exception cref="ArgumentException">The session's restored state holds no valid session
    /// key.</exception>
    /// <exception cref="InvalidDataException">
    /// The stored snapshot can no longer be read as messages; the inner exception can quote a
    /// fragment of it.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before the read completed. The exception of EF or the driver, if
    /// there was one, is the inner exception. SQLite doesn't interrupt a wait for a lock: there the
    /// call ends only when the lock is released or the command timeout passes.
    /// </exception>
    protected override async ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default
    )
    {
        RequireOpenTransactionOrNone("History reads");

        return await ReadAsync(Restore(context.Session), cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF, the snapshot that the session references does not exist in this scope, the store's
    /// context factory pools its contexts, or the save guard refused the record, as for another
    /// partition; nothing is saved.</exception>
    /// <exception cref="ArgumentException">The session's restored state holds no valid session
    /// key.</exception>
    /// <exception cref="InvalidDataException">
    /// The stored snapshot can no longer be read as messages; the inner exception can quote a
    /// fragment of it. Nothing is saved.
    /// </exception>
    /// <exception cref="AgentHistorySnapshotTooLargeException">The new snapshot's serialized
    /// messages exceed the provider's budget; nothing is saved.</exception>
    /// <exception cref="DbUpdateException">The database refused the insert.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled, and the store call then failed: in EF or the driver, by a refusal
    /// of the save guard, or because the reducer or the context factory ended with a cancellation
    /// of another token or an exception that has a <see cref="System.Data.Common.DbException"/> in
    /// its chain. That exception is the inner one. Any other failure of the reducer or the factory
    /// is thrown as it is, and a call that completes throws nothing. By then the reducer can have
    /// called a model, and without the caller's transaction the snapshot can have been stored.
    /// SQLite doesn't interrupt a wait for a lock: there the call ends only when the lock is
    /// released or the command timeout passes.
    /// </exception>
    protected override async ValueTask StoreChatHistoryAsync(
        InvokedContext context,
        CancellationToken cancellationToken = default
    )
    {
        // Refuse before the read and the consumer's reducer, which can call a model.
        RequireOpenTransactionOrNone("History writes");

        var current = Restore(context.Session);
        var messages = await ReadAsync(current, cancellationToken);
        messages.AddRange(context.RequestMessages);
        messages.AddRange(context.ResponseMessages ?? []);
        if (_reducer is not null)
            messages = await DatabaseCancellation.AwaitAndTranslateAsync(
                ReduceAsync(_reducer, messages, cancellationToken),
                cancellationToken
            );

        // Measure the stored text before staging so a refusal leaves nothing tracked or saved.
        var payload = JsonSerializer.Serialize(messages, _json);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > _maxSnapshotBytes)
            throw new AgentHistorySnapshotTooLargeException(bytes, _maxSnapshotBytes);

        var id = Guid.NewGuid().ToString("N");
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
        if (_database.Database.CurrentTransaction is { } transaction)
            await CallerCancellation.AwaitAndTranslateAsync(
                own.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken),
                cancellationToken
            );

        own.Add(
            new AgentHistorySnapshot
            {
                PartitionKey = _partitionKey,
                ConversationKey = _conversationKey,
                AgentKey = _agentKey,
                SessionKey = current.SessionKey,
                Id = id,
                ParentId = current.Head,
                Messages = payload,
            }
        );
        await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);

        current.Head = id;
        _state.SaveState(context.Session, current);

        async Task<TContext> CreateContextAsync() =>
            await _contexts.CreateDbContextAsync(cancellationToken);

        // The save is virtual, and an override can throw before it returns its task.
        async Task<int> SaveAsync() => await own.SaveChangesAsync(cancellationToken);
    }

    // The reducer can return a sequence that it produces only while it is read.
    private static async Task<List<ChatMessage>> ReduceAsync(
        IChatReducer reducer,
        List<ChatMessage> messages,
        CancellationToken cancellationToken
    ) => (await reducer.ReduceAsync(messages, cancellationToken)).ToList();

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

    // The session's state is restored from serialized sessions that the caller supplies.
    private HistoryState Restore(AgentSession? session)
    {
        var current = _state.GetOrInitializeState(session);
        PartitionedRecords.RequireKey(current.SessionKey, nameof(session));

        return current;
    }

    private async Task<List<ChatMessage>> ReadAsync(
        HistoryState current,
        CancellationToken cancellationToken
    )
    {
        if (current.Head is null)
            return [];

        var payload = await CallerCancellation.AwaitAndTranslateAsync(
            _database
                .Set<AgentHistorySnapshot>()
                .AsNoTracking()
                .Where(x =>
                    x.PartitionKey == _partitionKey
                    && x.ConversationKey == _conversationKey
                    && x.AgentKey == _agentKey
                    && x.SessionKey == current.SessionKey
                    && x.Id == current.Head
                )
                .Select(x => x.Messages)
                .SingleOrDefaultAsync(cancellationToken),
            cancellationToken
        )
            // MAF documents no exception for a history that is missing.
            ?? throw new InvalidOperationException(
                "The referenced history snapshot is unavailable in this scope."
            );
        byte[] stored;
        try
        {
            stored = Utf8.GetBytes(payload);
        }
        // Half a surrogate pair, which SQL Server can store.
        catch (ArgumentException error)
        {
            throw Unreadable(current, error);
        }

        // Only a JsonException is about the stored text here: an ArgumentException comes from a
        // converter or type of the consumer's own options.
        try
        {
            if (
                JsonSerializer.Deserialize<List<ChatMessage>>(stored, _json) is { } messages
                && !messages.Contains(null!)
            )
                return messages;
        }
        catch (JsonException error)
        {
            throw Unreadable(current, error);
        }

        throw Unreadable(current, null);
    }

    private static InvalidDataException Unreadable(HistoryState current, Exception? error) =>
        new($"The stored history snapshot {current.Head} cannot be read.", error);

    /// <summary>
    /// What the provider keeps in an agent session: which snapshot holds the session's history.
    /// </summary>
    internal sealed class HistoryState
    {
        /// <summary>
        /// The key of this session's history, generated when the state is created.
        /// </summary>
        public string SessionKey { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>
        /// The ID of the snapshot that holds the session's history, or null before one is saved.
        /// </summary>
        public string? Head { get; set; }
    }
}
