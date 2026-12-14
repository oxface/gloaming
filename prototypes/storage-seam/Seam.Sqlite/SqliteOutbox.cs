using System.Data;
using System.Data.Common;
using Gloaming.Messaging;
using Microsoft.Data.Sqlite;
using Seam.Contracts;

namespace Seam.Sqlite;

// The package's one command, quoting, clock and error rule. Base ADO.NET types, except the
// classifier, which needs SqliteException's codes (SQLite leaves DbException.SqlState null).
public static class SqliteSql
{
    public static string Quote(StorageTable table) => $"{Identifier(table.Schema)}.{Identifier(table.Name)}";

    public static string Identifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    // In-process database: "database time" is this host's clock, as integer Unix milliseconds.
    // 'now' is stable within one statement.
    internal const string Now = "CAST((julianday('now') - 2440587.5) * 86400000.0 AS INTEGER)";

    internal static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    internal static void Add(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    internal static DbConnection RequireConnection(DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return transaction.Connection
            ?? throw new InvalidOperationException("The transaction has no connection.");
    }

    // One writer per database: take the write lock as the transaction's first statement, so a
    // deferred caller transaction cannot read a snapshot and then fail to upgrade.
    internal static async Task TakeWriteLockAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            connection,
            transaction,
            $"UPDATE {table} SET rowid = rowid WHERE 0"
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class SqliteErrors
{
    public static bool IsUniqueViolation(DbException exception) =>
        exception is SqliteException { SqliteErrorCode: 19, SqliteExtendedErrorCode: 1555 or 2067 };

    public static bool IsBusy(DbException exception) =>
        exception is SqliteException { SqliteErrorCode: 5 or 6 };
}

public static class SqliteOutboxSchema
{
    public static string Create(StorageTable table)
    {
        string t = SqliteSql.Quote(table);
        string index = SqliteSql.Identifier(table.Schema) + "." + SqliteSql.Identifier(table.Name + "_pending");
        return $"""
            CREATE TABLE {t} (
                message_id TEXT PRIMARY KEY,
                destination TEXT NOT NULL,
                message_name TEXT NOT NULL,
                schema_version INTEGER NOT NULL CHECK (schema_version > 0),
                payload TEXT NOT NULL CHECK (json_valid(payload)),
                tenant_key TEXT NULL,
                queued_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                available_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                dispatched_at INTEGER NULL,
                lease_token TEXT NULL,
                lease_until INTEGER NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                revision INTEGER NOT NULL DEFAULT 0,
                failure_count INTEGER NOT NULL DEFAULT 0,
                last_failed_at INTEGER NULL,
                last_failure_code TEXT NULL CHECK (length(last_failure_code) <= 128),
                dead_lettered_at INTEGER NULL,
                CHECK ((lease_token IS NULL) = (lease_until IS NULL))
            ) STRICT;
            CREATE INDEX {index} ON {SqliteSql.Identifier(table.Name)} (available_at, lease_until, message_id)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            """;
    }
}

public sealed class SqliteOutbox<TStore>(StorageTable table) : IOutbox<TStore>
{
    private readonly string _table = SqliteSql.Quote(table);

    public async Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        var connection = SqliteSql.RequireConnection(transaction);
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table} (message_id, destination, message_name, schema_version, payload, tenant_key)
            VALUES (@id, @route, @name, @schema, @payload, @tenant)
            """
        );
        SqliteSql.Add(command, "id", message.MessageId);
        SqliteSql.Add(command, "route", message.RouteKey);
        SqliteSql.Add(command, "name", message.MessageName);
        SqliteSql.Add(command, "schema", message.SchemaVersion);
        SqliteSql.Add(command, "payload", message.Payload.GetRawText());
        SqliteSql.Add(command, "tenant", message.TenantKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Same contract as PostgreSQL. No SKIP LOCKED: each claim is a short write transaction.</summary>
public sealed class SqliteOutboxDispatcher<TStore>(
    StorageTable table,
    IMessagePublisher publisher,
    OutboxDispatchOptions options,
    IOutboxFailurePolicy<TStore>? policy = null
) : IOutboxDispatcher<TStore>
{
    private readonly string _table = SqliteSql.Quote(table);

    public async Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        bool opened = connection.State != ConnectionState.Open;
        if (opened)
            await connection.OpenAsync(cancellationToken);
        try
        {
            var claim = await ClaimAsync(connection, cancellationToken);
            if (claim is null)
                return OutboxDispatchResult.NoWork;

            var (token, message) = claim.Value;
            try
            {
                await publisher.PublishAsync(message, cancellationToken);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                return await RecordFailureAsync(connection, message, token, failure)
                    ? OutboxDispatchResult.FailureRecorded
                    : OutboxDispatchResult.ClaimLost;
            }

            return await CompleteAsync(connection, message.MessageId, token)
                ? OutboxDispatchResult.Published
                : OutboxDispatchResult.ClaimLost;
        }
        finally
        {
            if (opened)
                await connection.CloseAsync();
        }
    }

    private async Task<(Guid Token, OutgoingMessage Message)?> ClaimAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        // Serializable on the base API is Microsoft.Data.Sqlite's BEGIN IMMEDIATE.
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken
        );
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET lease_token = @token, lease_until = {SqliteSql.Now} + @durationMs,
                attempts = attempts + 1, revision = revision + 1
            WHERE message_id = (
                SELECT message_id FROM {_table}
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqliteSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})
                ORDER BY available_at, queued_at, message_id LIMIT 1)
            RETURNING message_id, destination, message_name, schema_version, payload, tenant_key
            """
        );
        Guid token = Guid.NewGuid();
        SqliteSql.Add(command, "token", token);
        SqliteSql.Add(command, "durationMs", (long)options.LeaseDuration.TotalMilliseconds);
        (Guid, OutgoingMessage)? claim = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
                claim = (
                    token,
                    RetainedEnvelope.Outgoing(
                        reader.GetGuid(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt32(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5)
                    )
                );
        }

        await transaction.CommitAsync(cancellationToken);
        return claim;
    }

    private async Task<bool> CompleteAsync(DbConnection connection, Guid id, Guid token)
    {
        // The write lock is held from BEGIN IMMEDIATE, so the fence needs no row lock.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable);
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET dispatched_at = {SqliteSql.Now}, lease_token = NULL, lease_until = NULL, revision = revision + 1
            WHERE message_id = @id AND lease_token = @token AND lease_until > {SqliteSql.Now}
            """
        );
        SqliteSql.Add(command, "id", id);
        SqliteSql.Add(command, "token", token);
        int changed = await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return changed == 1;
    }

    private async Task<bool> RecordFailureAsync(
        DbConnection connection,
        OutgoingMessage message,
        Guid token,
        Exception failure
    )
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable);
        long failureCount;
        await using (
            var select = SqliteSql.Command(
                connection,
                transaction,
                $"""
                SELECT failure_count FROM {_table}
                WHERE message_id = @id AND lease_token = @token AND lease_until > {SqliteSql.Now}
                """
            )
        )
        {
            SqliteSql.Add(select, "id", message.MessageId);
            SqliteSql.Add(select, "token", token);
            if (await select.ExecuteScalarAsync() is not long count)
                return false;
            failureCount = count + 1;
        }

        var (code, delay) = OutboxFailureRules.Normalize(
            policy is null
                ? new OutboxFailureDecision.RetryAfter(options.RetryDelay, "publication_failed")
                : policy.Decide(new(message, failure, failureCount))
        );
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, revision = revision + 1,
                last_failed_at = {SqliteSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @dead THEN {SqliteSql.Now} ELSE NULL END,
                available_at = CASE WHEN @dead THEN available_at ELSE {SqliteSql.Now} + @delayMs END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token AND lease_until > {SqliteSql.Now}
            """
        );
        SqliteSql.Add(command, "id", message.MessageId);
        SqliteSql.Add(command, "token", token);
        SqliteSql.Add(command, "code", code);
        SqliteSql.Add(command, "dead", delay is null);
        SqliteSql.Add(command, "delayMs", (long)(delay ?? TimeSpan.Zero).TotalMilliseconds);
        int changed = await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return changed == 1;
    }
}
