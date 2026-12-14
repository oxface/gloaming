using System.Data.Common;
using Gloaming.Messaging;
using Seam.Contracts;

namespace Seam.Sqlite;

public static class SqliteInboxSchema
{
    public static string Create(StorageTable table) =>
        $"""
            CREATE TABLE {SqliteSql.Quote(table)} (
                subscription_key TEXT NOT NULL,
                producer_key TEXT NOT NULL,
                message_id TEXT NOT NULL,
                message_name TEXT NOT NULL,
                schema_version INTEGER NOT NULL,
                payload TEXT NOT NULL CHECK (json_valid(payload)),
                received_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                available_at INTEGER NOT NULL DEFAULT ({SqliteSql.Now}),
                processed_at INTEGER NULL,
                failure_count INTEGER NOT NULL DEFAULT 0,
                last_failure_code TEXT NULL,
                PRIMARY KEY (subscription_key, producer_key, message_id)
            ) STRICT;
            """;
}

/// <summary>Same contract as PostgreSQL. The caller's transaction holds the database write lock throughout.</summary>
public sealed class SqliteInbox<TStore>(StorageTable table, TimeSpan retryDelay)
    : IInbox<TStore>,
        IInboxProcessor<TStore>
{
    private readonly string _table = SqliteSql.Quote(table);

    public async Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        var connection = SqliteSql.RequireConnection(transaction);
        // One writer: no concurrent insert can race this statement, so no recheck loop.
        await using var insert = SqliteSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table} (subscription_key, producer_key, message_id, message_name, schema_version, payload)
            VALUES (@sub, @producer, @id, @name, @schema, @payload)
            ON CONFLICT (subscription_key, producer_key, message_id) DO NOTHING
            RETURNING message_id
            """
        );
        SqliteSql.Add(insert, "sub", subscriptionKey);
        SqliteSql.Add(insert, "producer", message.ProducerKey);
        SqliteSql.Add(insert, "id", message.MessageId);
        SqliteSql.Add(insert, "name", message.MessageName);
        SqliteSql.Add(insert, "schema", message.SchemaVersion);
        SqliteSql.Add(insert, "payload", message.Payload.GetRawText());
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
        var connection = SqliteSql.RequireConnection(transaction);
        await SqliteSql.TakeWriteLockAsync(connection, transaction, _table, cancellationToken);
        IncomingMessage message;
        await using (
            var select = SqliteSql.Command(
                connection,
                transaction,
                $"""
                SELECT producer_key, message_id, message_name, schema_version, payload
                FROM {_table}
                WHERE subscription_key = @sub AND processed_at IS NULL AND available_at <= {SqliteSql.Now}
                ORDER BY available_at, received_at, message_id LIMIT 1
                """
            )
        )
        {
            SqliteSql.Add(select, "sub", subscriptionKey);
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

        const string savepoint = "gloaming_inbox_work";
        await transaction.SaveAsync(savepoint, cancellationToken);
        try
        {
            await handler.HandleAsync(new(message, transaction), cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            await transaction.RollbackAsync(savepoint);
            await using var account = SqliteSql.Command(
                connection,
                transaction,
                $"""
                UPDATE {_table}
                SET failure_count = failure_count + 1, last_failure_code = 'handler_failed',
                    available_at = {SqliteSql.Now} + @delayMs
                WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id
                """
            );
            SqliteSql.Add(account, "delayMs", (long)retryDelay.TotalMilliseconds);
            SqliteSql.Add(account, "sub", subscriptionKey);
            SqliteSql.Add(account, "producer", message.ProducerKey);
            SqliteSql.Add(account, "id", message.MessageId);
            await account.ExecuteNonQueryAsync();
            return InboxProcessingResult.FailureRecorded;
        }

        await using var complete = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table} SET processed_at = {SqliteSql.Now}
            WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id
            """
        );
        SqliteSql.Add(complete, "sub", subscriptionKey);
        SqliteSql.Add(complete, "producer", message.ProducerKey);
        SqliteSql.Add(complete, "id", message.MessageId);
        await complete.ExecuteNonQueryAsync(CancellationToken.None);
        return InboxProcessingResult.Processed;
    }
}

public static class SqliteReceiptSchema
{
    public static string Create(StorageTable table) =>
        $"""
            CREATE TABLE {SqliteSql.Quote(table)} (
                scope_key TEXT NOT NULL, operation TEXT NOT NULL, operation_id TEXT NOT NULL,
                input TEXT NOT NULL, result TEXT NOT NULL,
                PRIMARY KEY (scope_key, operation, operation_id)
            ) STRICT;
            """;
}

/// <summary>Command receipts: the database write lock already serializes every attempt.</summary>
public sealed class SqliteReceipts(StorageTable table)
{
    private readonly string _table = SqliteSql.Quote(table);

    public async Task<ReceiptAttempt> AcquireAsync(
        DbTransaction transaction,
        ReceiptKey key,
        string input,
        CancellationToken cancellationToken = default
    )
    {
        var connection = SqliteSql.RequireConnection(transaction);
        await SqliteSql.TakeWriteLockAsync(connection, transaction, _table, cancellationToken);
        await using var read = SqliteSql.Command(
            connection,
            transaction,
            $"SELECT input, result FROM {_table} WHERE scope_key = @s AND operation = @o AND operation_id = @i"
        );
        SqliteSql.Add(read, "s", key.Scope);
        SqliteSql.Add(read, "o", key.Operation);
        SqliteSql.Add(read, "i", key.OperationId);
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
        var connection = SqliteSql.RequireConnection(transaction);
        await using var insert = SqliteSql.Command(
            connection,
            transaction,
            $"INSERT INTO {_table} VALUES (@s, @o, @i, @input, @result)"
        );
        SqliteSql.Add(insert, "s", key.Scope);
        SqliteSql.Add(insert, "o", key.Operation);
        SqliteSql.Add(insert, "i", key.OperationId);
        SqliteSql.Add(insert, "input", input);
        SqliteSql.Add(insert, "result", result);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
