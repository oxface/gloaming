using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging;
using Seam.Contracts;

namespace Seam.Postgres;

/// <summary>The consumer-owned DDL, published as text for any migration tool (EF migrationBuilder.Sql, DbUp, psql).</summary>
public static class PostgresOutboxSchema
{
    public static string Create(StorageTable table)
    {
        string t = PostgresSql.Quote(table);
        string index = PostgresSql.Identifier(table.Name + "_pending");
        return $"""
            CREATE TABLE {t} (
                message_id uuid PRIMARY KEY,
                destination text NOT NULL,
                message_name text NOT NULL,
                schema_version integer NOT NULL CHECK (schema_version > 0),
                payload jsonb NOT NULL,
                tenant_key text NULL,
                queued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                dispatched_at timestamptz NULL,
                lease_token uuid NULL,
                lease_until timestamptz NULL,
                attempts bigint NOT NULL DEFAULT 0,
                revision bigint NOT NULL DEFAULT 0,
                failure_count bigint NOT NULL DEFAULT 0,
                last_failed_at timestamptz NULL,
                last_failure_code varchar(128) NULL,
                dead_lettered_at timestamptz NULL,
                CHECK ((lease_token IS NULL) = (lease_until IS NULL))
            );
            CREATE INDEX {index} ON {t} (available_at, lease_until, message_id)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            """;
    }
}

/// <summary>Produce side. A plain instance: construct it, or register it under any key.</summary>
public sealed class PostgresOutbox<TStore>(StorageTable table) : IOutbox<TStore>
{
    private readonly string _table = PostgresSql.Quote(table);

    public async Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        var connection = PostgresSql.RequireConnection(transaction);
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table} (message_id, destination, message_name, schema_version, payload, tenant_key)
            VALUES (@id, @route, @name, @schema, CAST(@payload AS jsonb), @tenant)
            """
        );
        PostgresSql.Add(command, "id", message.MessageId);
        PostgresSql.Add(command, "route", message.RouteKey);
        PostgresSql.Add(command, "name", message.MessageName);
        PostgresSql.Add(command, "schema", message.SchemaVersion);
        PostgresSql.Add(command, "payload", message.Payload.GetRawText());
        PostgresSql.Add(command, "tenant", message.TenantKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>One-message dispatch: claim (commit), publish outside any transaction, complete or account.</summary>
public sealed class PostgresOutboxDispatcher<TStore>(
    StorageTable table,
    IMessagePublisher publisher,
    OutboxDispatchOptions options,
    IOutboxFailurePolicy<TStore>? policy = null
) : IOutboxDispatcher<TStore>
{
    private readonly string _table = PostgresSql.Quote(table);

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
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            WITH candidate AS (
                SELECT message_id FROM {_table}
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= clock_timestamp()
                  AND (lease_until IS NULL OR lease_until <= clock_timestamp())
                ORDER BY available_at, queued_at, message_id
                FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE {_table} AS o
            SET lease_token = @token, lease_until = clock_timestamp() + @duration,
                attempts = o.attempts + 1, revision = o.revision + 1
            FROM candidate WHERE o.message_id = candidate.message_id
            RETURNING o.message_id, destination, message_name, schema_version, payload::text, tenant_key
            """
        );
        Guid token = Guid.NewGuid();
        PostgresSql.Add(command, "token", token);
        PostgresSql.Add(command, "duration", options.LeaseDuration);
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

    // Completion and accounting ignore cancellation (decision B2): cancelling them only turns a
    // known outcome into an uncertain one.
    private async Task<bool> CompleteAsync(DbConnection connection, Guid id, Guid token)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using (
            var locked = PostgresSql.Command(
                connection,
                transaction,
                $"""
                SELECT 1 FROM {_table}
                WHERE message_id = @id AND lease_token = @token AND lease_until > clock_timestamp()
                FOR UPDATE
                """
            )
        )
        {
            PostgresSql.Add(locked, "id", id);
            PostgresSql.Add(locked, "token", token);
            if (await locked.ExecuteScalarAsync() is null)
                return false;
        }

        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET dispatched_at = clock_timestamp(), lease_token = NULL, lease_until = NULL, revision = revision + 1
            WHERE message_id = @id AND lease_token = @token AND lease_until > clock_timestamp()
            """
        );
        PostgresSql.Add(command, "id", id);
        PostgresSql.Add(command, "token", token);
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
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        long failureCount;
        await using (
            var select = PostgresSql.Command(
                connection,
                transaction,
                $"""
                SELECT failure_count FROM {_table}
                WHERE message_id = @id AND lease_token = @token AND lease_until > clock_timestamp()
                FOR UPDATE
                """
            )
        )
        {
            PostgresSql.Add(select, "id", message.MessageId);
            PostgresSql.Add(select, "token", token);
            if (await select.ExecuteScalarAsync() is not long count)
                return false;
            failureCount = count + 1;
        }

        var (code, delay) = OutboxFailureRules.Normalize(
            policy is null
                ? new OutboxFailureDecision.RetryAfter(options.RetryDelay, "publication_failed")
                : policy.Decide(new(message, failure, failureCount))
        );
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, revision = revision + 1,
                last_failed_at = clock_timestamp(), last_failure_code = @code,
                dead_lettered_at = CASE WHEN @dead THEN clock_timestamp() ELSE NULL END,
                available_at = CASE WHEN @dead THEN available_at ELSE clock_timestamp() + @delay END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token AND lease_until > clock_timestamp()
            """
        );
        PostgresSql.Add(command, "id", message.MessageId);
        PostgresSql.Add(command, "token", token);
        PostgresSql.Add(command, "code", code);
        PostgresSql.Add(command, "dead", delay is null);
        PostgresSql.Add(command, "delay", delay ?? TimeSpan.Zero);
        int changed = await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return changed == 1;
    }
}
