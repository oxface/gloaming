using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Gloaming.Messaging;
using Seam.Contracts;

namespace Seam.Postgres;

public static class PostgresInboxSchema
{
    public static string Create(StorageTable table) =>
        $"""
            CREATE TABLE {PostgresSql.Quote(table)} (
                subscription_key text NOT NULL,
                producer_key text NOT NULL,
                message_id uuid NOT NULL,
                message_name text NOT NULL,
                schema_version integer NOT NULL,
                payload jsonb NOT NULL,
                received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                processed_at timestamptz NULL,
                failure_count bigint NOT NULL DEFAULT 0,
                last_failure_code varchar(128) NULL,
                PRIMARY KEY (subscription_key, producer_key, message_id)
            );
            """;
}

/// <summary>Intake and processing, both inside the caller's transaction.</summary>
public sealed class PostgresInbox<TStore>(StorageTable table, TimeSpan retryDelay)
    : IInbox<TStore>,
        IInboxProcessor<TStore>
{
    private readonly string _table = PostgresSql.Quote(table);

    public async Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        var connection = PostgresSql.RequireConnection(transaction);
        // The database package states its own isolation requirement on the base API.
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("Inbox intake requires ReadCommitted.");

        await using var insert = PostgresSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table} (subscription_key, producer_key, message_id, message_name, schema_version, payload)
            VALUES (@sub, @producer, @id, @name, @schema, CAST(@payload AS jsonb))
            ON CONFLICT (subscription_key, producer_key, message_id) DO NOTHING
            RETURNING message_id
            """
        );
        PostgresSql.Add(insert, "sub", subscriptionKey);
        PostgresSql.Add(insert, "producer", message.ProducerKey);
        PostgresSql.Add(insert, "id", message.MessageId);
        PostgresSql.Add(insert, "name", message.MessageName);
        PostgresSql.Add(insert, "schema", message.SchemaVersion);
        PostgresSql.Add(insert, "payload", message.Payload.GetRawText());
        return await insert.ExecuteScalarAsync(cancellationToken) is null
            ? InboxReceiveResult.AlreadyReceived
            : InboxReceiveResult.Queued;
    }

    public async Task<InboxProcessingResult> ProcessNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        CancellationToken cancellationToken = default
    )
    {
        var connection = PostgresSql.RequireConnection(transaction);
        IncomingMessage message;
        await using (
            var select = PostgresSql.Command(
                connection,
                transaction,
                $"""
                SELECT producer_key, message_id, message_name, schema_version, payload::text
                FROM {_table}
                WHERE subscription_key = @sub AND processed_at IS NULL AND available_at <= clock_timestamp()
                ORDER BY available_at, received_at, message_id
                FOR UPDATE SKIP LOCKED LIMIT 1
                """
            )
        )
        {
            PostgresSql.Add(select, "sub", subscriptionKey);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return InboxProcessingResult.NoWork;
            message = RetainedEnvelope.Incoming(
                reader.GetGuid(1),
                reader.GetString(0),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetString(4)
            );
        }

        // The row lock predates the savepoint, so rolling back the handler's effects keeps it.
        const string savepoint = "gloaming_inbox_work";
        await transaction.SaveAsync(savepoint, cancellationToken);
        try
        {
            await handler.HandleAsync(new(message, transaction), cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            await transaction.RollbackAsync(savepoint);
            await Account(connection, transaction, subscriptionKey, message);
            return InboxProcessingResult.FailureRecorded;
        }

        await using var complete = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table} SET processed_at = clock_timestamp()
            WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id
            """
        );
        PostgresSql.Add(complete, "sub", subscriptionKey);
        PostgresSql.Add(complete, "producer", message.ProducerKey);
        PostgresSql.Add(complete, "id", message.MessageId);
        await complete.ExecuteNonQueryAsync(CancellationToken.None);
        return InboxProcessingResult.Processed;
    }

    private async Task Account(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message
    )
    {
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, last_failure_code = 'handler_failed',
                available_at = clock_timestamp() + @delay
            WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id
            """
        );
        PostgresSql.Add(command, "delay", retryDelay);
        PostgresSql.Add(command, "sub", subscriptionKey);
        PostgresSql.Add(command, "producer", message.ProducerKey);
        PostgresSql.Add(command, "id", message.MessageId);
        await command.ExecuteNonQueryAsync();
    }
}

public static class PostgresReceiptSchema
{
    public static string Create(StorageTable table) =>
        $"""
            CREATE TABLE {PostgresSql.Quote(table)} (
                scope_key text NOT NULL, operation text NOT NULL, operation_id uuid NOT NULL,
                input text NOT NULL, result text NOT NULL,
                PRIMARY KEY (scope_key, operation, operation_id)
            );
            """;
}

/// <summary>Command receipts: a transaction advisory lock serializes attempts on one key.</summary>
public sealed class PostgresReceipts(StorageTable table)
{
    private readonly StorageTable _identity = table;
    private readonly string _table = PostgresSql.Quote(table);

    public async Task<ReceiptAttempt> AcquireAsync(
        DbTransaction transaction,
        ReceiptKey key,
        string input,
        CancellationToken cancellationToken = default
    )
    {
        var connection = PostgresSql.RequireConnection(transaction);
        await using (var @lock = PostgresSql.Command(connection, transaction, "SELECT pg_advisory_xact_lock(@key)"))
        {
            PostgresSql.Add(@lock, "key", LockKey(key));
            await @lock.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var read = PostgresSql.Command(
            connection,
            transaction,
            $"SELECT input, result FROM {_table} WHERE scope_key = @s AND operation = @o AND operation_id = @i"
        );
        PostgresSql.Add(read, "s", key.Scope);
        PostgresSql.Add(read, "o", key.Operation);
        PostgresSql.Add(read, "i", key.OperationId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new(null);
        if (reader.GetString(0) != input)
            throw new InvalidOperationException("Receipt conflict.");
        return new(reader.GetString(1));
    }

    public async Task RetainAsync(
        DbTransaction transaction,
        ReceiptKey key,
        string input,
        string result,
        CancellationToken cancellationToken = default
    )
    {
        var connection = PostgresSql.RequireConnection(transaction);
        await using var insert = PostgresSql.Command(
            connection,
            transaction,
            $"INSERT INTO {_table} VALUES (@s, @o, @i, @input, @result)"
        );
        PostgresSql.Add(insert, "s", key.Scope);
        PostgresSql.Add(insert, "o", key.Operation);
        PostgresSql.Add(insert, "i", key.OperationId);
        PostgresSql.Add(insert, "input", input);
        PostgresSql.Add(insert, "result", result);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private long LockKey(ReceiptKey key)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes(
                $"{_identity.Schema}\0{_identity.Name}\0{key.Scope}\0{key.Operation}\0{key.OperationId:D}"
            )
        );
        return BitConverter.ToInt64(hash, 0);
    }
}
