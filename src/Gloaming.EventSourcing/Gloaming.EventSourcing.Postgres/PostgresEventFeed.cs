using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Gloaming.EventSourcing.StorageAuthoring;
using Npgsql;

namespace Gloaming.EventSourcing.Postgres;

/// <summary>The committed feed installed by <see cref="PostgresEventFeedSchema"/>, on the caller's
/// Npgsql connection and transaction.</summary>
/// <remarks>
/// <see cref="EventFeed"/> holds the read, turn and activation sequences; this class issues their
/// PostgreSQL statements. Turns and activation require a ReadCommitted transaction. A transaction
/// advisory lock per feed, projection and generation excludes competing turns and activation and
/// returns <see cref="ProjectionTurnStatus.Busy"/> at once; a hash collision can cause extra
/// busy results. Activation fences source writers by locking the feed head row. Every command
/// inherits the connection string's <c>Command Timeout</c>.
/// </remarks>
public sealed class PostgresEventFeed : EventFeed
{
    // Set just before the reducer and released with the checkpoint's advance.
    private const string ReducerSavepoint = "gloaming_feed_reducer";

    private readonly string _head;
    private readonly string _entries;
    private readonly string _checkpoints;
    private readonly string _active;

    /// <summary>Binds the feed installed at a location, without opening a connection.</summary>
    /// <param name="location">The installed feed's schema and identity.</param>
    public PostgresEventFeed(EventFeedLocation location)
        : base(location)
    {
        _head = PostgresFeedSql.Table(location.Schema, "feed_head");
        _entries = PostgresFeedSql.Table(location.Schema, "feed_entries");
        _checkpoints = PostgresFeedSql.Table(location.Schema, "projection_checkpoints");
        _active = PostgresFeedSql.Table(location.Schema, "projection_active");
    }

    /// <inheritdoc />
    protected override void RequireTransaction(DbTransaction transaction)
    {
        if (
            transaction is not NpgsqlTransaction
            || transaction.IsolationLevel != IsolationLevel.ReadCommitted
        )
            throw new InvalidOperationException(
                "A feed turn or activation requires the caller's open ReadCommitted Npgsql transaction without an ambient transaction."
            );
    }

    /// <inheritdoc />
    protected override async Task<RetainedFeedPage> ReadRetainedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        FeedCursor after,
        FeedLimits limits,
        CancellationToken cancellationToken
    )
    {
        // `e.position >= @position` bounds the primary-key scan; the rest filters only the rows
        // that share the cursor's position: one transaction's rows, or one baseline row.
        await using var command = PostgresFeedSql.Command(
            connection,
            transaction,
            $"""
            WITH head AS MATERIALIZED (SELECT position, protocol, feed_id,
                    COALESCE(last_transaction = pg_catalog.pg_current_xact_id_if_assigned(), false) captured
                FROM {_head} WHERE singleton),
            candidates AS MATERIALIZED (
                SELECT e.* FROM {_entries} e CROSS JOIN head h
                WHERE e.position >= @position AND e.position <= h.position
                    AND (e.position > @position OR (@source IS NOT NULL AND
                        (e.source, e.stream_sort, e.version, e.event_sort) > (@source COLLATE "C", @stream COLLATE "C", @version, @event COLLATE "C")))
                ORDER BY e.position, e.source, e.stream_sort, e.version, e.event_sort LIMIT @count
            ), bounded AS (
                SELECT *, sum(envelope_bytes) OVER (ORDER BY position, source, stream_sort, version, event_sort) total,
                    row_number() OVER (ORDER BY position, source, stream_sort, version, event_sort) ordinal FROM candidates
            )
            SELECT h.position, h.protocol, h.feed_id, h.captured, b.position, b.source, b.stream_key::text, b.version,
                b.event_key::text, CASE WHEN b.total <= @bytes AND b.ordinal <= @max THEN b.envelope::text END, b.envelope_bytes
            FROM head h LEFT JOIN bounded b ON true
            ORDER BY b.position, b.source, b.stream_sort, b.version, b.event_sort
            """
        );
        PostgresFeedSql.Parameter(command, "position", after.Position);
        PostgresFeedSql.Parameter(command, "source", after.Source);
        PostgresFeedSql.Parameter(command, "stream", after.StreamKey);
        PostgresFeedSql.Parameter(command, "version", after.Version);
        PostgresFeedSql.Parameter(command, "event", after.EventKey);
        PostgresFeedSql.Parameter(command, "count", limits.MaxEvents + 1);
        PostgresFeedSql.Parameter(command, "max", limits.MaxEvents);
        PostgresFeedSql.Parameter(command, "bytes", limits.MaxPayloadBytes);
        var rows = await DriverRows.ReadAsync(command, PageRow, cancellationToken);
        return new(
            rows.LastOrDefault().Head,
            rows.Select(row => row.Entry).OfType<RetainedFeedEntry>().ToList().AsReadOnly()
        );
    }

    // The head, which each row repeats, and the row's entry, if there is one after the cursor.
    private static (RetainedFeedHead? Head, RetainedFeedEntry? Entry) PageRow(DbDataReader reader)
    {
        // A transaction that captured rows would read its own uncommitted publication.
        if (reader.GetBoolean(3))
            throw new InvalidOperationException(
                "The read's transaction captured feed rows it has not committed."
            );

        return (
            new(reader.GetInt32(1), reader.GetGuid(2), reader.GetInt64(0)),
            reader.IsDBNull(4)
                ? null
                : new(
                    reader.GetInt64(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetInt64(7),
                    reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetInt64(10)
                )
        );
    }

    /// <inheritdoc />
    protected override async Task<bool> TryLockAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        byte[] key = SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(
                new[] { "gloaming.projection.v1", Location.FeedId.ToString("D"), name, generation }
            )
        );
        await using var command = PostgresFeedSql.Command(
            transaction,
            "SELECT pg_catalog.pg_try_advisory_xact_lock(@key)"
        );
        PostgresFeedSql.Parameter(command, "key", BinaryPrimitives.ReadInt64BigEndian(key));
        return (bool)
            (await DriverCallCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken))!;
    }

    /// <inheritdoc />
    protected override async Task StartCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        string definitionId,
        string cursor,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"""
            INSERT INTO {_checkpoints}(name, generation, definition, cursor)
            VALUES(@name, @generation, @definition, @cursor) ON CONFLICT(name, generation) DO NOTHING
            """
        );
        PostgresFeedSql.Parameter(command, "name", name);
        PostgresFeedSql.Parameter(command, "generation", generation);
        PostgresFeedSql.Parameter(command, "definition", definitionId);
        PostgresFeedSql.Parameter(command, "cursor", cursor);
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedCheckpoint?> ReadCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"SELECT definition, cursor FROM {_checkpoints} WHERE name = @name AND generation = @generation FOR UPDATE"
        );
        PostgresFeedSql.Parameter(command, "name", name);
        PostgresFeedSql.Parameter(command, "generation", generation);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedCheckpoint(reader.GetString(0), reader.GetString(1)),
            cancellationToken
        );
        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    protected override Task GuardTransactionAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    ) =>
        DriverCallCancellation.RunAsync(
            async token =>
            {
                await transaction.SaveAsync(ReducerSavepoint, token);
                return true;
            },
            cancellationToken
        );

    /// <inheritdoc />
    protected override async Task<bool> AdvanceCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        string definitionId,
        string afterCursor,
        string nextCursor,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"""
            RELEASE SAVEPOINT {ReducerSavepoint};
            UPDATE {_checkpoints} SET cursor = @next
            WHERE name = @name AND generation = @generation AND definition = @definition AND cursor = @after
            """
        );
        PostgresFeedSql.Parameter(command, "next", nextCursor);
        PostgresFeedSql.Parameter(command, "name", name);
        PostgresFeedSql.Parameter(command, "generation", generation);
        PostgresFeedSql.Parameter(command, "definition", definitionId);
        PostgresFeedSql.Parameter(command, "after", afterCursor);

        // Npgsql hands out an ended transaction's object again for the next one on its connection,
        // so the object can't show that the reducer replaced the transaction. The savepoint is gone
        // with it, and PostgreSQL then runs nothing after the failed release.
        return await DriverCallCancellation.RunAsync(
            async token =>
            {
                try
                {
                    return await command.ExecuteNonQueryAsync(token) == 1;
                }
                catch (PostgresException missing)
                    when (missing.SqlState == PostgresErrorCodes.InvalidSavepointSpecification)
                {
                    throw new InvalidOperationException(
                        "A reducer must not end the turn's transaction, or release or roll back to a savepoint it did not set.",
                        missing
                    );
                }
            },
            cancellationToken
        );
    }

    /// <inheritdoc />
    protected override async Task<RetainedFeedHead?> FenceAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"SELECT protocol, feed_id, position FROM {_head} WHERE singleton FOR UPDATE"
        );
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedFeedHead(
                reader.GetInt32(0),
                reader.GetGuid(1),
                reader.GetInt64(2)
            ),
            cancellationToken
        );
        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    protected override async Task<string?> ReadActiveAsync(
        DbTransaction transaction,
        string name,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"SELECT generation FROM {_active} WHERE name = @name FOR UPDATE"
        );
        PostgresFeedSql.Parameter(command, "name", name);
        return await DriverCallCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken)
            as string;
    }

    /// <inheritdoc />
    protected override async Task<bool> HasEntriesAfterAsync(
        DbTransaction transaction,
        FeedCursor cursor,
        CancellationToken cancellationToken
    )
    {
        // A bounded metadata query avoids transferring an oversized poison envelope at activation.
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"""
            SELECT EXISTS(SELECT 1 FROM {_entries} e
                WHERE e.position >= @position AND (e.position > @position OR (@source IS NOT NULL AND
                    (e.source, e.stream_sort, e.version, e.event_sort) > (@source COLLATE "C", @stream COLLATE "C", @version, @event COLLATE "C"))))
            """
        );
        PostgresFeedSql.Parameter(command, "position", cursor.Position);
        PostgresFeedSql.Parameter(command, "source", cursor.Source);
        PostgresFeedSql.Parameter(command, "stream", cursor.StreamKey);
        PostgresFeedSql.Parameter(command, "version", cursor.Version);
        PostgresFeedSql.Parameter(command, "event", cursor.EventKey);
        return (bool)
            (await DriverCallCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken))!;
    }

    /// <inheritdoc />
    protected override async Task WriteActiveAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresFeedSql.Command(
            transaction,
            $"""
            INSERT INTO {_active}(name, generation) VALUES(@name, @generation)
            ON CONFLICT(name) DO UPDATE SET generation = EXCLUDED.generation
            """
        );
        PostgresFeedSql.Parameter(command, "name", name);
        PostgresFeedSql.Parameter(command, "generation", generation);
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }
}
