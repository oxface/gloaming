using System.Text;
using System.Text.Json;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.EntityFrameworkCore;

/// <summary>Native MAF history backed by immutable, checkpoint-referenced context snapshots.</summary>
public sealed class EfChatHistoryProvider<TContext> : ChatHistoryProvider
    where TContext : DbContext
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    private readonly TContext database;
    private readonly IDbContextFactory<TContext> _contexts;
    private readonly string partitionKey;
    private readonly string conversationKey;
    private readonly string agentKey;
    private readonly IChatReducer? reducer;
    private readonly int maxSnapshotBytes;
    private readonly JsonSerializerOptions json;
    private readonly ProviderSessionState<HistoryState> state;

    /// <summary>Creates a scoped provider. Consumer keys grant no authority; writers must serialize conversation turns.</summary>
    /// <param name="database">The caller-owned context the store reads through; a write uses its connection and current transaction.</param>
    /// <param name="contexts">
    /// Creates the context each write saves its one row in, so the caller's own pending changes stay
    /// pending. Its contexts must admit the same partition as <paramref name="database"/>. A pooled
    /// factory is refused.
    /// </param>
    /// <param name="partitionKey">The trusted opaque partition key.</param>
    /// <param name="conversationKey">The trusted opaque conversation key.</param>
    /// <param name="agentKey">The agent key, which also names the native session state.</param>
    /// <param name="reducer">An optional native reducer applied to each new snapshot before it is measured.</param>
    /// <param name="serializerOptions">Optional message serializer options, copied and frozen; defaults to native MAF options.</param>
    /// <param name="maxSnapshotBytes">
    /// The largest UTF-8 byte length of one snapshot's serialized messages, measured after
    /// reduction. A larger snapshot is refused with <see cref="AgentHistorySnapshotTooLargeException"/>
    /// before it is staged. Defaults to 8 MiB.
    /// </param>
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

        this.database = database;
        _contexts = contexts;
        this.partitionKey = partitionKey;
        this.conversationKey = conversationKey;
        this.agentKey = agentKey;
        this.reducer = reducer;
        this.maxSnapshotBytes = maxSnapshotBytes;
        json = new(serializerOptions ?? AgentAbstractionsJsonUtilities.DefaultOptions);
        json.MakeReadOnly(populateMissingResolver: true);
        state = new(_ => new HistoryState(), "gloaming:history:" + agentKey);
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => [state.StateKey];

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The context's transaction was ended underneath
    /// EF, or the snapshot that the session references does not exist in this scope.</exception>
    /// <exception cref="InvalidDataException">The stored snapshot can no longer be read as messages;
    /// the inner exception can quote a fragment of it.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read completed.
    /// The exception of EF or the driver, if there was one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there the call ends only when the lock is released or the command
    /// timeout passes.</exception>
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
    /// <exception cref="InvalidDataException">The stored snapshot can no longer be read as messages;
    /// the inner exception can quote a fragment of it. Nothing is saved.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the store call completed.
    /// The exception of EF or the driver, if there was one, is the inner exception, and so is a refusal
    /// of the save guard after the cancellation. SQLite doesn't interrupt a wait for a lock: there the
    /// call ends only when the lock is released or the command timeout passes.</exception>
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
        if (reducer is not null)
            messages = [.. await reducer.ReduceAsync(messages, cancellationToken)];

        // Measure the stored text before staging so a refusal leaves nothing tracked or saved.
        var payload = JsonSerializer.Serialize(messages, json);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > maxSnapshotBytes)
            throw new AgentHistorySnapshotTooLargeException(bytes, maxSnapshotBytes);

        var id = Guid.NewGuid().ToString("N");
        // Saving on the caller's context would also save whatever else it tracks.
        await using var own = await _contexts.CreateDbContextAsync(cancellationToken);
        // A pooled context would carry the caller's connection to its next user.
        if (own.ContextId.Lease != 0)
            throw new InvalidOperationException(
                "Give the store a context factory without pooling."
            );

        own.Database.SetDbConnection(database.Database.GetDbConnection());
        if (database.Database.CurrentTransaction is { } transaction)
            await own.Database.UseTransactionAsync(
                transaction.GetDbTransaction(),
                cancellationToken
            );

        own.Add(
            new AgentHistorySnapshot
            {
                PartitionKey = partitionKey,
                ConversationKey = conversationKey,
                AgentKey = agentKey,
                SessionKey = current.SessionKey,
                Id = id,
                ParentId = current.Head,
                Messages = payload,
            }
        );
        await CallerCancellation.AwaitAndTranslateAsync(
            own.SaveChangesAsync(cancellationToken),
            cancellationToken
        );

        current.Head = id;
        state.SaveState(context.Session, current);
    }

    // A call may run without a transaction, but not outside the one the caller believes it is in.
    private void RequireOpenTransactionOrNone(string operation)
    {
        if (
            database.Database.CurrentTransaction is not null
            && CallerTransaction.FindOpen(database) is null
        )
            throw new InvalidOperationException(
                $"{operation} require the caller's transaction to be open, or none."
            );
    }

    // Native session state is restored from caller-supplied serialized sessions.
    private HistoryState Restore(AgentSession? session)
    {
        var current = state.GetOrInitializeState(session);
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
            database
                .Set<AgentHistorySnapshot>()
                .AsNoTracking()
                .Where(x =>
                    x.PartitionKey == partitionKey
                    && x.ConversationKey == conversationKey
                    && x.AgentKey == agentKey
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
                JsonSerializer.Deserialize<List<ChatMessage>>(stored, json) is { } messages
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

    /// <summary>Native session state stores an immutable snapshot reference, not a mutable latest-history query.</summary>
    public sealed class HistoryState
    {
        /// <summary>Identifies one native agent-session history lifetime.</summary>
        public string SessionKey { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>The exact selected snapshot, or null before the first successful invocation.</summary>
        public string? Head { get; set; }
    }
}
