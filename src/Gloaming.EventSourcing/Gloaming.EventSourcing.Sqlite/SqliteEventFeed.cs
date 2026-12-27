using System.Data.Common;
using Gloaming.EventSourcing.StorageAuthoring;
using Microsoft.Data.Sqlite;

namespace Gloaming.EventSourcing.Sqlite;

/// <summary>The committed feed installed by <see cref="SqliteEventFeedSchema"/>, on the caller's
/// Microsoft.Data.Sqlite connection and transaction.</summary>
/// <remarks>
/// <see cref="EventFeed"/> holds the read, turn and activation sequences; this class issues their
/// SQLite statements. A turn or activation takes the database write lock with its first statement
/// and holds it until the caller's transaction ends, so it excludes every other turn and every
/// writer of the database, business writes included, for as long as the reducer runs. A
/// competitor waits for the lock up to its connection's busy timeout and then fails with the
/// driver's <c>SQLITE_BUSY</c> error, so a SQLite turn or activation never returns
/// <see cref="ProjectionTurnStatus.Busy"/>. Keep reducers short. Every command inherits its
/// connection's default timeout: the connection string's <c>Default Timeout</c>, until
/// <c>SqliteConnection.DefaultTimeout</c> is set. EF's SQLite provider sets it to its
/// <c>CommandTimeout</c> option on a connection that EF creates or that you pass to
/// <c>UseSqlite</c>, not on one set with <c>SetDbConnection</c>.
/// </remarks>
public sealed class SqliteEventFeed : EventFeed
{
    private readonly string _head;
    private readonly string _entries;
    private readonly string _checkpoints;
    private readonly string _active;

    /// <summary>Binds the feed installed at a location, without opening a connection.</summary>
    /// <param name="location">The installed feed's database and identity.</param>
    public SqliteEventFeed(EventFeedLocation location)
        : base(location)
    {
        _head = SqliteFeedSql.Table(location.Schema, "feed_head");
        _entries = SqliteFeedSql.Table(location.Schema, "feed_entries");
        _checkpoints = SqliteFeedSql.Table(location.Schema, "projection_checkpoints");
        _active = SqliteFeedSql.Table(location.Schema, "projection_active");
    }

    /// <inheritdoc />
    protected override void RequireTransaction(DbTransaction transaction)
    {
        if (transaction is not SqliteTransaction)
            throw new InvalidOperationException(
                "A feed turn or activation requires the caller's open Microsoft.Data.Sqlite transaction without an ambient transaction."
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
        // Each captured row has its own position, so the cursor's position alone bounds the
        // read. One statement reads head and entries in one snapshot.
        await using var command = SqliteFeedSql.Command(
            connection,
            transaction,
            $"""
            SELECT h.position, h.protocol, h.feed_id, b.position, b.source, b.stream_key, b.version,
                b.event_key, CASE WHEN b.total <= @bytes AND b.ordinal <= @max THEN b.envelope END, b.envelope_bytes
            FROM {_head} h LEFT JOIN (
                SELECT c.*, sum(c.envelope_bytes) OVER (ORDER BY c.position) total,
                    row_number() OVER (ORDER BY c.position) ordinal
                FROM (SELECT e.* FROM {_entries} e
                    WHERE e.position > @position AND e.position <= (SELECT position FROM {_head} WHERE singleton = 1)
                    ORDER BY e.position LIMIT @count) c
            ) b ON 1
            WHERE h.singleton = 1
            ORDER BY b.position
            """
        );
        SqliteFeedSql.Parameter(command, "position", after.Position);
        SqliteFeedSql.Parameter(command, "count", limits.MaxEvents + 1);
        SqliteFeedSql.Parameter(command, "max", limits.MaxEvents);
        SqliteFeedSql.Parameter(command, "bytes", limits.MaxPayloadBytes);
        await using var reader = await DatabaseCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        RetainedFeedHead? retained = null;
        var rows = new List<RetainedFeedEntry>();
        while (await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken))
        {
            retained = new(
                reader.GetInt32(1),
                SqliteFeedSql.FeedId(reader, 2, _head),
                reader.GetInt64(0)
            );
            if (reader.IsDBNull(3))
                continue;

            rows.Add(
                new(
                    reader.GetInt64(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.GetInt64(9)
                )
            );
        }

        return new(retained, rows.AsReadOnly());
    }

    /// <inheritdoc />
    protected override async Task<bool> TryLockAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        // A write that changes nothing takes the database write lock, which is every
        // generation's lock: a deferred transaction then reads the last writer's commit and
        // cannot later fail to upgrade. A transaction that already holds the lock is unaffected.
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"UPDATE {_head} SET position = position WHERE 0"
        );
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
        return true;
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
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"""
            INSERT INTO {_checkpoints}(name, generation, definition, cursor)
            VALUES(@name, @generation, @definition, @cursor) ON CONFLICT(name, generation) DO NOTHING
            """
        );
        SqliteFeedSql.Parameter(command, "name", name);
        SqliteFeedSql.Parameter(command, "generation", generation);
        SqliteFeedSql.Parameter(command, "definition", definitionId);
        SqliteFeedSql.Parameter(command, "cursor", cursor);
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedCheckpoint?> ReadCheckpointAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        // The write lock taken first holds the row.
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"SELECT definition, cursor FROM {_checkpoints} WHERE name = @name AND generation = @generation"
        );
        SqliteFeedSql.Parameter(command, "name", name);
        SqliteFeedSql.Parameter(command, "generation", generation);
        await using var reader = await DatabaseCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        return await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken)
            ? new(reader.GetString(0), reader.GetString(1))
            : null;
    }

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
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"""
            UPDATE {_checkpoints} SET cursor = @next
            WHERE name = @name AND generation = @generation AND definition = @definition AND cursor = @after
            """
        );
        SqliteFeedSql.Parameter(command, "next", nextCursor);
        SqliteFeedSql.Parameter(command, "name", name);
        SqliteFeedSql.Parameter(command, "generation", generation);
        SqliteFeedSql.Parameter(command, "definition", definitionId);
        SqliteFeedSql.Parameter(command, "after", afterCursor);
        return await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken)
            == 1;
    }

    /// <inheritdoc />
    protected override async Task<RetainedFeedHead?> FenceAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        // The write lock taken first already excludes every source writer.
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"SELECT protocol, feed_id, position FROM {_head} WHERE singleton = 1"
        );
        await using var reader = await DatabaseCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        return await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken)
            ? new(reader.GetInt32(0), SqliteFeedSql.FeedId(reader, 1, _head), reader.GetInt64(2))
            : null;
    }

    /// <inheritdoc />
    protected override async Task<string?> ReadActiveAsync(
        DbTransaction transaction,
        string name,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"SELECT generation FROM {_active} WHERE name = @name"
        );
        SqliteFeedSql.Parameter(command, "name", name);
        return await DatabaseCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken)
            as string;
    }

    /// <inheritdoc />
    protected override async Task<bool> HasEntriesAfterAsync(
        DbTransaction transaction,
        FeedCursor cursor,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"SELECT EXISTS(SELECT 1 FROM {_entries} WHERE position > @position)"
        );
        SqliteFeedSql.Parameter(command, "position", cursor.Position);
        return (long)
                (
                    await DatabaseCancellation.RunAsync(
                        command.ExecuteScalarAsync,
                        cancellationToken
                    )
                )! == 1;
    }

    /// <inheritdoc />
    protected override async Task WriteActiveAsync(
        DbTransaction transaction,
        string name,
        string generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteFeedSql.Command(
            transaction,
            $"""
            INSERT INTO {_active}(name, generation) VALUES(@name, @generation)
            ON CONFLICT(name) DO UPDATE SET generation = excluded.generation
            """
        );
        SqliteFeedSql.Parameter(command, "name", name);
        SqliteFeedSql.Parameter(command, "generation", generation);
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }
}
