using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite dead-letter inspection and operator retry for one outbox table.</summary>
/// <remarks>
/// Every operation runs SQL on the caller's transaction; the caller commits. SQLite has no grants or
/// row security, so reads see every row of the lane: authorize each call in consumer code. Construct
/// it directly or register it with
/// <see cref="SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDeadLetters{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqliteOutboxDeadLetters<TStore> : IOutboxDeadLetters<TStore>
{
    private const string Operation = "Outbox dead-letter operations";
    private const string Columns = """
        message_id, destination, message_name, schema_version, revision, attempts, failure_count,
        failures_since_redrive, queued_at, dead_lettered_at, last_failure_code, last_failed_at,
        redrive_count, last_redriven_at
        """;

    private readonly StorageTable identity;
    private readonly string table;

    /// <summary>Binds the operations to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    public SqliteOutboxDeadLetters(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        this.table = SqliteSql.Quote(table);
        identity = table;
    }

    /// <inheritdoc />
    public async Task<OutboxDeadLetterPage> ListAsync(
        DbTransaction transaction,
        string routeKey,
        OutboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SqliteSql.RequireKey(routeKey);
        ArgumentNullException.ThrowIfNull(query);

        var request = DeadLetterPageRequest.Admit(
            "outbox",
            identity,
            [routeKey],
            query.PageSize,
            query.FailureCode,
            query.After
        );
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, Operation);

        await using var command = DeadLetters(transaction, routeKey);
        command.CommandText += SqliteDeadLetterPages.Page(command, request);
        var (items, next) = await SqliteDeadLetterPages.ReadAsync(
            command,
            request,
            Read,
            item => (item.DeadLetteredAt, item.MessageId),
            cancellationToken
        );
        return new(items, next);
    }

    /// <inheritdoc />
    public async Task<OutboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SqliteSql.RequireKey(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, Operation);

        await using var command = DeadLetters(transaction, routeKey);
        command.CommandText += " AND message_id = @id";
        SqliteSql.Parameter(command, "id", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc />
    public async Task<OutboxRetryResult> RetryAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SqliteSql.RequireKey(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, Operation);

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET dead_lettered_at = NULL, available_at = {SqliteSql.Now}, failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = {SqliteSql.Now}
            WHERE destination = @route AND message_id = @id AND revision = @revision
                AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
                AND lease_token IS NULL AND lease_until IS NULL
            """
        );
        SqliteSql.Parameter(command, "route", routeKey);
        SqliteSql.Parameter(command, "id", messageId);
        SqliteSql.Parameter(command, "revision", expectedRevision);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        return changed == 1 ? OutboxRetryResult.Retried : OutboxRetryResult.NotApplied;
    }

    private DbCommand DeadLetters(DbTransaction transaction, string routeKey)
    {
        var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT {Columns} FROM {table}
            WHERE destination = @route AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        SqliteSql.Parameter(command, "route", routeKey);
        return command;
    }

    private static OutboxDeadLetter Read(DbDataReader reader) =>
        new(
            SqliteSql.Id(reader, 0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            SqliteSql.Time(reader, 8),
            SqliteSql.Time(reader, 9),
            reader.GetString(10),
            SqliteSql.Time(reader, 11),
            reader.GetInt64(12),
            SqliteSql.OptionalTime(reader, 13)
        );
}
