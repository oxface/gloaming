using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL dead-letter inspection, operator redrive and discard for one outbox table.</summary>
/// <remarks>
/// Every operation runs SQL on the caller's transaction; the caller commits. Reads see the rows the
/// connection's login can see under PostgreSQL grants and row-level security; EF query filters don't
/// apply. Authorize each call in consumer code. Construct it directly or register it with
/// <see cref="PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDeadLetters{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class PostgresOutboxDeadLetters<TStore> : IOutboxDeadLetters<TStore>
{
    private const string Operation = "Outbox dead-letter operations";
    private const string Columns = """
        message_id, route_key, message_name, schema_version, revision, attempts, failure_count,
        failures_since_redrive, queued_at, dead_lettered_at, last_failure_code, last_failed_at,
        redrive_count, last_redriven_at
        """;

    private readonly string _table;
    private readonly StorageTable _identity;

    /// <summary>Binds the operations to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresOutboxDeadLetters(StorageTable table)
    {
        _table = PostgresSql.Quote(table);
        _identity = table;
    }

    /// <inheritdoc />
    public async Task<DeadLetterPage<OutboxDeadLetter>> ListAsync(
        DbTransaction transaction,
        string routeKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));

        var request = DeadLetterPageRequest.Admit("outbox", _identity, [routeKey], query);
        DriverTransaction.RequireOpen(transaction, Operation);

        await using var command = DeadLetters(transaction, routeKey);
        command.CommandText += PostgresDeadLetterPager.Page(command, request);
        return await PostgresDeadLetterPager.ReadAsync(command, request, Read, cancellationToken);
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
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        DriverTransaction.RequireOpen(transaction, Operation);

        await using var command = DeadLetters(transaction, routeKey);
        command.CommandText += " AND message_id = @id";
        PostgresSql.Parameter(command, "id", messageId);
        var rows = await DriverRows.ReadAsync(command, Read, cancellationToken);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    public async Task<DeadLetterRedriveResult> RedriveAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        await using var command = OnObserved(
            transaction,
            $"""
            UPDATE {_table}
            SET dead_lettered_at = NULL, available_at = statement_timestamp(), failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = statement_timestamp()
            """,
            routeKey,
            messageId,
            expectedRevision
        );
        int changed = await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
        return changed == 1 ? DeadLetterRedriveResult.Redriven : DeadLetterRedriveResult.NotApplied;
    }

    /// <inheritdoc />
    public async Task<DeadLetterDiscardResult> DiscardAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        await using var command = OnObserved(
            transaction,
            $"DELETE FROM {_table}",
            routeKey,
            messageId,
            expectedRevision
        );
        int changed = await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
        return changed == 1
            ? DeadLetterDiscardResult.Discarded
            : DeadLetterDiscardResult.NotApplied;
    }

    // The statement on the one dead letter that is still as the operator observed it: a redrive and a
    // discard apply under the same condition.
    private static DbCommand OnObserved(
        DbTransaction transaction,
        string statement,
        string routeKey,
        Guid messageId,
        long expectedRevision
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        DriverTransaction.RequireOpen(transaction, Operation);

        var command = PostgresSql.Command(
            transaction,
            $"""
            {statement}
            WHERE route_key = @route AND message_id = @id AND revision = @revision
                AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL AND lease_token IS NULL AND lease_until IS NULL
            """
        );
        PostgresSql.Parameter(command, "route", routeKey);
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "revision", expectedRevision);
        return command;
    }

    private DbCommand DeadLetters(DbTransaction transaction, string routeKey)
    {
        var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT {Columns} FROM {_table}
            WHERE route_key = @route AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        PostgresSql.Parameter(command, "route", routeKey);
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
            PostgresSql.OptionalTime(reader, 13)
        );
}
