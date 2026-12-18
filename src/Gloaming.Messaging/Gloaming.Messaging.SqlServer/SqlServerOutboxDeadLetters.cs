using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server dead-letter inspection and operator retry for one outbox table.</summary>
/// <remarks>
/// Every operation runs SQL on the caller's transaction; the caller commits. Reads see the rows the
/// connection's login can see under its SQL Server permissions; EF query filters don't
/// apply. Authorize each call in consumer code. Construct it directly or register it with
/// <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDeadLetters{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqlServerOutboxDeadLetters<TStore> : IOutboxDeadLetters<TStore>
{
    private const string Operation = "Outbox dead-letter operations";
    private const string Columns = """
        message_id, destination, message_name, schema_version, revision, attempts, failure_count,
        failures_since_redrive, queued_at, dead_lettered_at, last_failure_code, last_failed_at,
        redrive_count, last_redriven_at
        """;

    private readonly string table;
    private readonly StorageTable identity;

    /// <summary>Binds the operations to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    public SqlServerOutboxDeadLetters(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        this.table = SqlServerSql.Quote(table);
        identity = table;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">A key is blank or longer than 200 characters.</exception>
    public async Task<OutboxDeadLetterPage> ListAsync(
        DbTransaction transaction,
        string routeKey,
        OutboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SqlServerSql.RequireKey(routeKey);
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
        SqlServerSql.RequireTransaction(transaction, Operation, readCommitted: false);

        await using var command = Lane(transaction, routeKey);
        command.CommandText = DeadLetterPager.Page(command, request, Columns, table, LaneFilter);
        var (items, next) = await DeadLetterPager.ReadAsync(
            command,
            request,
            Read,
            item => (item.DeadLetteredAt, item.MessageId),
            cancellationToken
        );
        return new(items, next);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">A key is blank or longer than 200 characters.</exception>
    public async Task<OutboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SqlServerSql.RequireKey(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        SqlServerSql.RequireTransaction(transaction, Operation, readCommitted: false);

        await using var command = Lane(transaction, routeKey);
        command.CommandText =
            $"SELECT {Columns} FROM {table} WHERE {LaneFilter} AND message_id = @id";
        SqlServerSql.Parameter(command, "id", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">A key is blank or longer than 200 characters.</exception>
    public async Task<OutboxRetryResult> RetryAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        SqlServerSql.RequireKey(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        cancellationToken.ThrowIfCancellationRequested();
        SqlServerSql.RequireTransaction(transaction, Operation, readCommitted: false);

        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET dead_lettered_at = NULL, available_at = {SqlServerSql.Now}, failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = {SqlServerSql.Now}
            WHERE destination = @route AND message_id = @id AND revision = @revision
                AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
                AND lease_token IS NULL AND lease_until IS NULL
            """
        );
        SqlServerSql.Parameter(command, "route", routeKey);
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "revision", expectedRevision);
        int changed = await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
        return changed == 1 ? OutboxRetryResult.Retried : OutboxRetryResult.NotApplied;
    }

    private const string LaneFilter =
        "destination = @route AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL";

    // A command bound to the lane; the caller sets its text.
    private static DbCommand Lane(DbTransaction transaction, string routeKey)
    {
        var command = SqlServerSql.Command(transaction, "");
        SqlServerSql.Parameter(command, "route", routeKey);
        return command;
    }

    private static OutboxDeadLetter Read(DbDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetFieldValue<DateTimeOffset>(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.GetString(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            reader.GetInt64(12),
            SqlServerSql.Time(reader, 13)
        );
}
