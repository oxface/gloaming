using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.StorageAuthoring;

namespace Gloaming.EventSourcing;

/// <summary>Reads pages, runs projection turns and activates generations over one installed
/// committed feed, on the caller's connection and transaction.</summary>
/// <remarks>
/// <para>The sequences are the same on every database and are defined here; each database package
/// derives a sealed feed that issues its database's statements.</para>
/// <para>The object holds the feed location and opens no connection. A turn or activation runs on
/// the caller's transaction, and the caller commits it when the result asks for it
/// (<see cref="ProjectionTurnStatus.Applied"/>, <see cref="ActivationStatus.Activated"/>) or rolls
/// it back; any exception leaves the outcome to the caller, who rolls back. A caller that wants the
/// commit and its uncertainty handled, and an EF context for the reducer, uses the EF projection
/// runner instead.</para>
/// <para>Gloaming's database packages derive this class; it is not a supported extension point, and
/// its protected steps may change in any release together with those packages.</para>
/// </remarks>
public abstract class EventFeed
{
    // Correctness: one captured source-row object around the 64 levels a payload can have. Every
    // admitted payload fits, and rows that other writers nest deeper are refused.
    private const int MaxEnvelopeDepth = 65;

    /// <summary>Binds a database package's feed to an installed feed's location.</summary>
    /// <param name="location">The installed feed's schema and identity.</param>
    protected EventFeed(EventFeedLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);

        Location = location;
    }

    /// <summary>The installed feed's schema and identity.</summary>
    public EventFeedLocation Location { get; }

    /// <summary>Reads one page of committed events after a cursor, in one snapshot, with no writes
    /// or consumer callback.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction on that connection, or null to read
    /// outside one. It must not have captured feed rows it has not committed.</param>
    /// <param name="after">The cursor to read after; it must belong to this feed.</param>
    /// <param name="limits">The page's event and byte limits.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The events, the cursor to continue from and the feed head.</returns>
    /// <exception cref="ArgumentException">The cursor belongs to another feed.</exception>
    /// <exception cref="FeedEventTooLargeException">The first event after the cursor exceeds the
    /// byte limit.</exception>
    /// <exception cref="InvalidDataException">The installed feed's identity or a stored event can
    /// no longer be read, such as an envelope that nests deeper than 65 containers; the inner
    /// exception can quote a fragment of the event.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended or belongs to another
    /// connection, the connection is not one the database package accepts, the installed feed
    /// differs from this one, the cursor is past the feed's head, or, on PostgreSQL, the
    /// transaction has captured rows it has not committed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there the call ends only when the lock is released or the
    /// command timeout passes.</exception>
    public Task<FeedPage> ReadAsync(
        DbConnection connection,
        DbTransaction? transaction,
        FeedCursor after,
        FeedLimits limits,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(limits);
        if (after.FeedId != Location.FeedId)
            throw new ArgumentException("The cursor belongs to another feed.", nameof(after));

        // SqlClient and Microsoft.Data.Sqlite clear the connection of an ended transaction; Npgsql
        // keeps it and refuses the transaction's commands itself.
        if (transaction is { Connection: null })
            throw new InvalidOperationException(
                "A feed read requires the caller's transaction to be open, or none."
            );
        if (transaction is not null && transaction.Connection != connection)
            throw new InvalidOperationException(
                "The caller's transaction belongs to another connection."
            );

        return PageAsync(connection, transaction, after, limits, cancellationToken);
    }

    /// <summary>Runs one projection turn on the caller's transaction, applying the next page of
    /// events and advancing the generation's checkpoint.</summary>
    /// <remarks>
    /// <para>The turn takes the generation lock, creates the checkpoint at
    /// <see cref="FeedCursor.Start"/> on the first turn, reads the page after it, lets the reducer
    /// write that page's output and advances the checkpoint.</para>
    /// <para>The reducer writes generation-qualified output on the turn's transaction; it must not
    /// end that transaction, append source events or perform external effects, and it can run again
    /// after a rollback. Commit when the result is <see cref="ProjectionTurnStatus.Applied"/>;
    /// <see cref="ProjectionTurnStatus.NoWork"/> and <see cref="ProjectionTurnStatus.Busy"/> wrote
    /// nothing. Roll back after an exception. A reducer that ends the transaction, whether or not
    /// it then begins another, fails the turn before the checkpoint advances, but what it committed
    /// stays committed. Microsoft.Data.Sqlite does not learn of a <c>COMMIT</c> sent as SQL text:
    /// after one, the turn does not fail and the checkpoint is stored apart from the output.</para>
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, under the database package's
    /// isolation rule.</param>
    /// <param name="generation">The generation to advance.</param>
    /// <param name="projection">The reducer that writes a page's output.</param>
    /// <param name="limits">The page's event and byte limits.</param>
    /// <param name="cancellationToken">Cancels the turn.</param>
    /// <returns><see cref="ProjectionTurnStatus.Applied"/>,
    /// <see cref="ProjectionTurnStatus.NoWork"/> or <see cref="ProjectionTurnStatus.Busy"/>, with
    /// the page read for the first two.</returns>
    /// <exception cref="FeedEventTooLargeException">The first event after the checkpoint exceeds
    /// the byte limit.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current; the
    /// transaction has ended or is not one the database package accepts; the generation's
    /// checkpoint holds another definition, belongs to another feed or was changed outside this
    /// turn; the installed feed differs from this one or the checkpoint is past its head; on
    /// PostgreSQL, the transaction has captured rows it has not committed; or the reducer ended the
    /// transaction (see the remarks).</exception>
    /// <exception cref="InvalidDataException">The checkpoint's stored cursor, the installed feed's
    /// identity or a stored event can no longer be read; the inner exception can quote a fragment
    /// of it.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the turn
    /// completed. When the driver or the reducer then threw a cancellation with another token, or an
    /// exception that has a <see cref="DbException"/> in it, that is the inner exception. Roll the
    /// transaction back: the generation's first checkpoint and the reducer's output can already be
    /// written in it. SQLite doesn't interrupt a wait for a lock: there the call ends only when the
    /// lock is released or the command timeout passes.</exception>
    public async Task<ProjectionTurnResult> ProjectNextAsync(
        DbTransaction transaction,
        ProjectionGeneration generation,
        IProjection projection,
        FeedLimits limits,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(limits);
        var connection = Begin(transaction, cancellationToken);

        if (
            !await TryLockAsync(
                transaction,
                generation.Name,
                generation.Generation,
                cancellationToken
            )
        )
            return new(ProjectionTurnStatus.Busy);

        await StartCheckpointAsync(
            transaction,
            generation.Name,
            generation.Generation,
            generation.DefinitionId,
            FeedCursor.Start(Location.FeedId).Value,
            cancellationToken
        );
        var (definition, after) = await CheckpointAsync(
            transaction,
            generation.Name,
            generation.Generation,
            cancellationToken
        );
        if (!StringComparer.Ordinal.Equals(definition, generation.DefinitionId))
            throw new InvalidOperationException(
                "This generation retains another reducer definition. Use a new generation."
            );

        var page = await PageAsync(connection, transaction, after, limits, cancellationToken);
        // An idle turn has nothing to retain, so it writes nothing. A first turn is never idle: its
        // checkpoint starts at position 0, and an installed feed's head is at least 1.
        if (page.Events.Count == 0 && page.Next.Equals(after))
            return new(ProjectionTurnStatus.NoWork, page);

        await GuardTransactionAsync(transaction, cancellationToken);
        if (page.Events.Count > 0)
        {
            await DatabaseCancellation.RunAsync(
                async token =>
                {
                    await projection.ApplyAsync(transaction, generation.Generation, page, token);
                    return true;
                },
                cancellationToken
            );
            if (transaction.Connection is null)
                throw new InvalidOperationException(
                    "The projection completed the turn's transaction."
                );
        }

        if (
            !await AdvanceCheckpointAsync(
                transaction,
                generation.Name,
                generation.Generation,
                generation.DefinitionId,
                after.Value,
                page.Next.Value,
                cancellationToken
            )
        )
            throw new InvalidOperationException(
                "The original checkpoint was changed outside this turn."
            );

        return new(ProjectionTurnStatus.Applied, page);
    }

    /// <summary>Makes a caught-up candidate generation the active one, on the caller's
    /// transaction.</summary>
    /// <remarks>
    /// <para>The activation takes the candidate's generation lock and locks the feed head, so no
    /// source writer captures until the transaction ends. It changes the pointer only when the
    /// pointer names the expected generation and the feed holds no event after the candidate's
    /// checkpoint.</para>
    /// <para>Commit when the result is <see cref="ActivationStatus.Activated"/>; the other results
    /// wrote nothing. Roll back after an exception.</para>
    /// </remarks>
    /// <param name="transaction">The caller's open transaction, under the database package's
    /// isolation rule.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The candidate generation, which has a checkpoint.</param>
    /// <param name="expectedActiveGeneration">The generation the pointer must name now, or null
    /// when it must name none.</param>
    /// <param name="cancellationToken">Cancels the activation.</param>
    /// <returns>The activation outcome.</returns>
    /// <exception cref="ArgumentException">A name or generation is blank, longer than 256
    /// characters or contains NUL.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended or is not one the database package accepts, the candidate has no
    /// checkpoint, the installed feed or the checkpoint belongs to another feed, or the checkpoint
    /// is past the feed's head.</exception>
    /// <exception cref="InvalidDataException">The checkpoint's stored cursor or the installed
    /// feed's identity can no longer be read; the inner exception can quote a fragment of
    /// it.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the activation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing.</exception>
    public async Task<ActivationResult> ActivateAsync(
        DbTransaction transaction,
        string name,
        string generation,
        string? expectedActiveGeneration,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ProjectionGeneration.Identity(name);
        ProjectionGeneration.Identity(generation);
        if (expectedActiveGeneration is not null)
            ProjectionGeneration.Identity(expectedActiveGeneration);

        Begin(transaction, cancellationToken);
        if (!await TryLockAsync(transaction, name, generation, cancellationToken))
            return new(ActivationStatus.Busy);

        var (_, cursor) = await CheckpointAsync(transaction, name, generation, cancellationToken);
        var head = await FenceAsync(transaction, cancellationToken);
        RequireHead(head, cursor.Position);

        string? active = await ReadActiveAsync(transaction, name, cancellationToken);
        if (StringComparer.Ordinal.Equals(active, generation))
            return new(ActivationStatus.AlreadyActive);

        if (!StringComparer.Ordinal.Equals(active, expectedActiveGeneration))
            return new(ActivationStatus.Conflict);

        if (await HasEntriesAfterAsync(transaction, cursor, cancellationToken))
            return new(ActivationStatus.NotCaughtUp);

        await WriteActiveAsync(transaction, name, generation, cancellationToken);
        return new(ActivationStatus.Activated);
    }

    /// <summary>Refuses a transaction that the database's turns and activations cannot run
    /// on.</summary>
    /// <remarks>It checks what the database package requires, such as the driver and the isolation
    /// level, and is called before any statement.</remarks>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <exception cref="InvalidOperationException">The transaction does not meet the database
    /// package's requirements.</exception>
    protected abstract void RequireTransaction(DbTransaction transaction);

    /// <summary>Reads the feed head and the entries after a cursor, in one snapshot.</summary>
    /// <remarks>It returns at most <see cref="FeedLimits.MaxEvents"/> plus one entries after the
    /// cursor through the head, in feed order. An entry carries its envelope text only when it is
    /// among the first <see cref="FeedLimits.MaxEvents"/> and the stored envelope bytes through it
    /// stay within <see cref="FeedLimits.MaxPayloadBytes"/>.</remarks>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction on it, or null.</param>
    /// <param name="after">The cursor to read after.</param>
    /// <param name="limits">The page limits.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The head, null when no head row exists, and the entries.</returns>
    protected abstract Task<RetainedFeedPage> ReadRetainedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        FeedCursor after,
        FeedLimits limits,
        CancellationToken cancellationToken
    );

    /// <summary>Takes the generation lock for the rest of the transaction, or reports that another
    /// transaction holds it.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The generation.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>True when this transaction holds the lock.</returns>
    protected abstract Task<bool> TryLockAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    );

    /// <summary>Inserts the generation's checkpoint at the given cursor unless one
    /// exists.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The generation.</param>
    /// <param name="definitionId">The reducer's definition identifier.</param>
    /// <param name="cursor">The starting cursor value.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>A task that completes when the checkpoint exists.</returns>
    protected abstract Task StartCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        string definitionId,
        string cursor,
        CancellationToken cancellationToken
    );

    /// <summary>Reads the generation's checkpoint and holds it until the transaction
    /// ends.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The generation.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>The stored checkpoint, or null when none exists.</returns>
    protected abstract Task<RetainedCheckpoint?> ReadCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    );

    /// <summary>Lets the checkpoint's advance find out whether the reducer that runs next left the
    /// caller's transaction in place.</summary>
    /// <remarks>Called once in every turn that advances its checkpoint, just before the reducer,
    /// also when the page is empty and no reducer runs. Does nothing by default, which is enough
    /// where the driver refuses an ended transaction from then on. Where the transaction can look
    /// open again, the feed marks it here.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>A task that completes when the reducer may run.</returns>
    protected virtual Task GuardTransactionAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    /// <summary>Moves the checkpoint from one cursor to the next when it still holds the first and
    /// the definition.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The generation.</param>
    /// <param name="definitionId">The stored definition identifier.</param>
    /// <param name="afterCursor">The cursor value the turn read after.</param>
    /// <param name="nextCursor">The cursor value to store.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>True when exactly one checkpoint moved.</returns>
    /// <exception cref="InvalidOperationException">The mark that
    /// <see cref="GuardTransactionAsync"/> set is gone.</exception>
    protected abstract Task<bool> AdvanceCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        string definitionId,
        string afterCursor,
        string nextCursor,
        CancellationToken cancellationToken
    );

    /// <summary>Reads the feed head and holds it until the transaction ends, so no source writer
    /// can capture meanwhile.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>The head, or null when no head row exists.</returns>
    protected abstract Task<RetainedFeedHead?> FenceAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    );

    /// <summary>Reads the projection's active generation and holds the pointer until the
    /// transaction ends.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>The active generation, or null when the projection has none.</returns>
    protected abstract Task<string?> ReadActiveAsync(
        DbTransaction transaction,
        string name,
        CancellationToken cancellationToken
    );

    /// <summary>Checks whether any feed entry follows the cursor, without reading
    /// envelopes.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="cursor">The candidate's checkpoint cursor.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>True when an entry follows the cursor.</returns>
    protected abstract Task<bool> HasEntriesAfterAsync(
        DbTransaction transaction,
        FeedCursor cursor,
        CancellationToken cancellationToken
    );

    /// <summary>Sets the projection's active pointer to the generation.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The generation to activate.</param>
    /// <param name="cancellationToken">Cancels the step.</param>
    /// <returns>A task that completes when the pointer is written.</returns>
    protected abstract Task WriteActiveAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    );

    private DbConnection Begin(DbTransaction transaction, CancellationToken cancellationToken)
    {
        // An ended transaction has no connection, as in ReadAsync.
        if (
            System.Transactions.Transaction.Current is not null
            || transaction.Connection is not { } connection
        )
            throw new InvalidOperationException(
                "A feed turn or activation requires the caller's open transaction without an ambient transaction."
            );

        RequireTransaction(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        return connection;
    }

    private async Task<(string Definition, FeedCursor Cursor)> CheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        var checkpoint = await ReadCheckpointAsync(transaction, name, generation, cancellationToken)
            ?? throw new InvalidOperationException("No retained candidate checkpoint exists.");
        FeedCursor cursor;
        try
        {
            cursor = FeedCursor.Parse(checkpoint.Cursor);
        }
        catch (Exception error) when (error is ArgumentException or FormatException)
        {
            throw new InvalidDataException(
                $"The retained checkpoint cursor of projection {name}, generation {generation}, cannot be read.",
                error
            );
        }

        if (cursor.FeedId != Location.FeedId)
            throw new InvalidOperationException("The checkpoint belongs to another feed.");

        return (checkpoint.DefinitionId, cursor);
    }

    private void RequireHead(RetainedFeedHead? head, long position)
    {
        if (
            head is null
            || head.Protocol != 1
            || head.FeedId != Location.FeedId
            || position > head.Position
        )
            throw new InvalidOperationException(
                "The retained feed identity, protocol or cursor head differs."
            );
    }

    private async Task<FeedPage> PageAsync(
        DbConnection connection,
        DbTransaction? transaction,
        FeedCursor after,
        FeedLimits limits,
        CancellationToken cancellationToken
    )
    {
        var retained = await ReadRetainedAsync(
            connection,
            transaction,
            after,
            limits,
            cancellationToken
        );
        RequireHead(retained.Head, after.Position);

        var events = new List<FeedEvent>();
        bool more = false;
        foreach (var entry in retained.Entries)
        {
            if (entry.Envelope is null)
            {
                if (events.Count == 0)
                    throw new FeedEventTooLargeException(
                        entry.Position,
                        entry.Source,
                        entry.EventKey,
                        entry.EnvelopeBytes
                    );

                more = true;
                break;
            }

            events.Add(Event(entry, entry.Envelope));
        }

        FeedCursor next = more
            ? FeedCursor.After(Location.FeedId, events[^1])
            : FeedCursor.Fence(Location.FeedId, retained.Head!.Position);
        return new(events.AsReadOnly(), next, retained.Head!.Position, more);
    }

    private static FeedEvent Event(RetainedFeedEntry entry, string envelope)
    {
        try
        {
            return new(
                entry.Position,
                entry.Source,
                Json(entry.StreamKey),
                entry.Version,
                Json(entry.EventKey),
                Json(envelope)
            );
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(
                $"The retained event at position {entry.Position} in {entry.Source}, stream version {entry.Version}, cannot be read.",
                error
            );
        }
    }

    private static JsonElement Json(string value)
    {
        // The envelope adds one container to a supported payload. Keep nesting bounded
        // independently of the page byte budget.
        using var parsed = JsonDocument.Parse(
            value,
            new JsonDocumentOptions { MaxDepth = MaxEnvelopeDepth }
        );
        return parsed.RootElement.Clone();
    }
}
