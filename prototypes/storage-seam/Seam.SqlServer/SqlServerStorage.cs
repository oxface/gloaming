using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Gloaming.Messaging;
using Microsoft.Data.SqlClient;
using Seam.Contracts;

namespace Seam.SqlServer;

public static class SqlServerSql
{
    public static string Quote(StorageTable table) => $"{Identifier(table.Schema)}.{Identifier(table.Name)}";

    public static string Identifier(string name) => "[" + name.Replace("]", "]]") + "]";

    internal const string Now = "SYSDATETIMEOFFSET()";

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
        if (value is null)
            parameter.DbType = DbType.String;
        command.Parameters.Add(parameter);
    }

    internal static DbConnection RequireConnection(DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return transaction.Connection
            ?? throw new InvalidOperationException("The transaction has no connection.");
    }
}

public static class SqlServerErrors
{
    public static bool IsUniqueViolation(DbException exception) =>
        exception is SqlException { Number: 2627 or 2601 };

    public static bool IsDeadlockOrLockTimeout(DbException exception) =>
        exception is SqlException { Number: 1205 or 1222 };
}

public static class SqlServerOutboxSchema
{
    public static string Create(StorageTable table)
    {
        string t = SqlServerSql.Quote(table);
        return $"""
            CREATE TABLE {t} (
                message_id uniqueidentifier NOT NULL PRIMARY KEY,
                destination nvarchar(400) NOT NULL,
                message_name nvarchar(400) NOT NULL,
                schema_version int NOT NULL CHECK (schema_version > 0),
                payload nvarchar(max) NOT NULL CHECK (ISJSON(payload) = 1),
                tenant_key nvarchar(400) NULL,
                queued_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
                available_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
                dispatched_at datetimeoffset NULL,
                lease_token uniqueidentifier NULL,
                lease_until datetimeoffset NULL,
                attempts bigint NOT NULL DEFAULT 0,
                revision bigint NOT NULL DEFAULT 0,
                failure_count bigint NOT NULL DEFAULT 0,
                last_failed_at datetimeoffset NULL,
                last_failure_code nvarchar(128) NULL,
                dead_lettered_at datetimeoffset NULL,
                CHECK ((lease_token IS NULL AND lease_until IS NULL) OR (lease_token IS NOT NULL AND lease_until IS NOT NULL))
            );
            -- Key order matches the claim's ORDER BY: with a sort, UPDLOCK would lock every row it
            -- reads and READPAST would make other workers see no work.
            CREATE INDEX {SqlServerSql.Identifier(table.Name + "_pending")} ON {t} (available_at, queued_at, message_id)
                INCLUDE (lease_until)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL;
            """;
    }
}

public sealed class SqlServerOutbox<TStore>(StorageTable table) : IOutbox<TStore>
{
    private readonly string _table = SqlServerSql.Quote(table);

    public async Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        var connection = SqlServerSql.RequireConnection(transaction);
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table} (message_id, destination, message_name, schema_version, payload, tenant_key)
            VALUES (@id, @route, @name, @schema, @payload, @tenant)
            """
        );
        SqlServerSql.Add(command, "id", message.MessageId);
        SqlServerSql.Add(command, "route", message.RouteKey);
        SqlServerSql.Add(command, "name", message.MessageName);
        SqlServerSql.Add(command, "schema", message.SchemaVersion);
        SqlServerSql.Add(command, "payload", message.Payload.GetRawText());
        SqlServerSql.Add(command, "tenant", message.TenantKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Same contract. READPAST/UPDLOCK replaces SKIP LOCKED; OUTPUT replaces RETURNING.</summary>
public sealed class SqlServerOutboxDispatcher<TStore>(
    StorageTable table,
    IMessagePublisher publisher,
    OutboxDispatchOptions options,
    IOutboxFailurePolicy<TStore>? policy = null
) : IOutboxDispatcher<TStore>
{
    private readonly string _table = SqlServerSql.Quote(table);

    public async Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    )
    {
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

    private async Task<(Guid, OutgoingMessage)?> ClaimAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            WITH candidate AS (
                SELECT TOP (1) * FROM {_table} WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now})
                ORDER BY available_at, queued_at, message_id)
            UPDATE candidate
            SET lease_token = @token, lease_until = DATEADD(millisecond, @durationMs, {SqlServerSql.Now}),
                attempts = attempts + 1, revision = revision + 1
            OUTPUT inserted.message_id, inserted.destination, inserted.message_name, inserted.schema_version,
                   inserted.payload, inserted.tenant_key;
            """
        );
        Guid token = Guid.NewGuid();
        SqlServerSql.Add(command, "token", token);
        SqlServerSql.Add(command, "durationMs", (int)options.LeaseDuration.TotalMilliseconds);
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
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using (
            var locked = SqlServerSql.Command(
                connection,
                transaction,
                $"""
                SELECT 1 FROM {_table} WITH (UPDLOCK, ROWLOCK)
                WHERE message_id = @id AND lease_token = @token AND lease_until > {SqlServerSql.Now}
                """
            )
        )
        {
            SqlServerSql.Add(locked, "id", id);
            SqlServerSql.Add(locked, "token", token);
            if (await locked.ExecuteScalarAsync() is null)
                return false;
        }

        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET dispatched_at = {SqlServerSql.Now}, lease_token = NULL, lease_until = NULL, revision = revision + 1
            WHERE message_id = @id AND lease_token = @token AND lease_until > {SqlServerSql.Now}
            """
        );
        SqlServerSql.Add(command, "id", id);
        SqlServerSql.Add(command, "token", token);
        int changed = await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return changed == 1;
    }

    private async Task<bool> RecordFailureAsync(DbConnection connection, OutgoingMessage message, Guid token, Exception failure)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        long failureCount;
        await using (
            var select = SqlServerSql.Command(
                connection,
                transaction,
                $"""
                SELECT failure_count FROM {_table} WITH (UPDLOCK, ROWLOCK)
                WHERE message_id = @id AND lease_token = @token AND lease_until > {SqlServerSql.Now}
                """
            )
        )
        {
            SqlServerSql.Add(select, "id", message.MessageId);
            SqlServerSql.Add(select, "token", token);
            if (await select.ExecuteScalarAsync() is not long count)
                return false;
            failureCount = count + 1;
        }

        var (code, delay) = OutboxFailureRules.Normalize(
            policy is null
                ? new OutboxFailureDecision.RetryAfter(options.RetryDelay, "publication_failed")
                : policy.Decide(new(message, failure, failureCount))
        );
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, revision = revision + 1,
                last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @dead = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = CASE WHEN @dead = 1 THEN available_at ELSE DATEADD(millisecond, @delayMs, {SqlServerSql.Now}) END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token AND lease_until > {SqlServerSql.Now}
            """
        );
        SqlServerSql.Add(command, "id", message.MessageId);
        SqlServerSql.Add(command, "token", token);
        SqlServerSql.Add(command, "code", code);
        SqlServerSql.Add(command, "dead", delay is null);
        SqlServerSql.Add(command, "delayMs", (int)(delay ?? TimeSpan.Zero).TotalMilliseconds);
        int changed = await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return changed == 1;
    }
}

public static class SqlServerInboxSchema
{
    public static string Create(StorageTable table) =>
        $"""
            CREATE TABLE {SqlServerSql.Quote(table)} (
                subscription_key nvarchar(200) NOT NULL,
                producer_key nvarchar(200) NOT NULL,
                message_id uniqueidentifier NOT NULL,
                message_name nvarchar(400) NOT NULL,
                schema_version int NOT NULL,
                payload nvarchar(max) NOT NULL CHECK (ISJSON(payload) = 1),
                received_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
                available_at datetimeoffset NOT NULL DEFAULT SYSDATETIMEOFFSET(),
                processed_at datetimeoffset NULL,
                failure_count bigint NOT NULL DEFAULT 0,
                last_failure_code nvarchar(128) NULL,
                PRIMARY KEY (subscription_key, producer_key, message_id)
            );
            """;
}

public sealed class SqlServerInbox<TStore>(StorageTable table, TimeSpan retryDelay)
    : IInbox<TStore>,
        IInboxProcessor<TStore>
{
    private readonly string _table = SqlServerSql.Quote(table);

    public async Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        var connection = SqlServerSql.RequireConnection(transaction);
        await using var insert = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            IF NOT EXISTS (SELECT 1 FROM {_table} WITH (UPDLOCK, HOLDLOCK)
                           WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id)
                INSERT INTO {_table} (subscription_key, producer_key, message_id, message_name, schema_version, payload)
                VALUES (@sub, @producer, @id, @name, @schema, @payload);
            SELECT @@ROWCOUNT;
            """
        );
        SqlServerSql.Add(insert, "sub", subscriptionKey);
        SqlServerSql.Add(insert, "producer", message.ProducerKey);
        SqlServerSql.Add(insert, "id", message.MessageId);
        SqlServerSql.Add(insert, "name", message.MessageName);
        SqlServerSql.Add(insert, "schema", message.SchemaVersion);
        SqlServerSql.Add(insert, "payload", message.Payload.GetRawText());
        return Convert.ToInt32(await insert.ExecuteScalarAsync(cancellationToken)) == 1
            ? InboxReceiveResult.Queued
            : InboxReceiveResult.AlreadyReceived;
    }

    public async Task<InboxProcessingResult> ProcessNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        CancellationToken cancellationToken = default
    )
    {
        var connection = SqlServerSql.RequireConnection(transaction);
        IncomingMessage message;
        await using (
            var select = SqlServerSql.Command(
                connection,
                transaction,
                $"""
                SELECT TOP (1) producer_key, message_id, message_name, schema_version, payload
                FROM {_table} WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE subscription_key = @sub AND processed_at IS NULL AND available_at <= {SqlServerSql.Now}
                ORDER BY available_at, received_at, message_id
                """
            )
        )
        {
            SqlServerSql.Add(select, "sub", subscriptionKey);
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
            await using var account = SqlServerSql.Command(
                connection,
                transaction,
                $"""
                UPDATE {_table}
                SET failure_count = failure_count + 1, last_failure_code = 'handler_failed',
                    available_at = DATEADD(millisecond, @delayMs, {SqlServerSql.Now})
                WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id
                """
            );
            SqlServerSql.Add(account, "delayMs", (int)retryDelay.TotalMilliseconds);
            SqlServerSql.Add(account, "sub", subscriptionKey);
            SqlServerSql.Add(account, "producer", message.ProducerKey);
            SqlServerSql.Add(account, "id", message.MessageId);
            await account.ExecuteNonQueryAsync();
            return InboxProcessingResult.FailureRecorded;
        }

        await using var complete = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table} SET processed_at = {SqlServerSql.Now}
            WHERE subscription_key = @sub AND producer_key = @producer AND message_id = @id
            """
        );
        SqlServerSql.Add(complete, "sub", subscriptionKey);
        SqlServerSql.Add(complete, "producer", message.ProducerKey);
        SqlServerSql.Add(complete, "id", message.MessageId);
        await complete.ExecuteNonQueryAsync(CancellationToken.None);
        return InboxProcessingResult.Processed;
    }
}

public static class SqlServerReceiptSchema
{
    public static string Create(StorageTable table) =>
        $"""
            CREATE TABLE {SqlServerSql.Quote(table)} (
                scope_key nvarchar(200) NOT NULL, operation nvarchar(200) NOT NULL, operation_id uniqueidentifier NOT NULL,
                input nvarchar(max) NOT NULL, result nvarchar(max) NOT NULL,
                PRIMARY KEY (scope_key, operation, operation_id)
            );
            """;
}

/// <summary>Command receipts: a transaction-owned sp_getapplock serializes attempts on one key.</summary>
public sealed class SqlServerReceipts(StorageTable table)
{
    private readonly StorageTable _identity = table;
    private readonly string _table = SqlServerSql.Quote(table);

    public async Task<ReceiptAttempt> AcquireAsync(DbTransaction transaction, ReceiptKey key, string input)
    {
        var connection = SqlServerSql.RequireConnection(transaction);
        await using (
            var @lock = SqlServerSql.Command(
                connection,
                transaction,
                """
                DECLARE @status int;
                EXEC @status = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;
                SELECT @status;
                """
            )
        )
        {
            SqlServerSql.Add(@lock, "resource", Resource(key));
            int status = Convert.ToInt32(await @lock.ExecuteScalarAsync());
            if (status < 0)
                throw new InvalidOperationException($"sp_getapplock returned {status}.");
        }

        await using var read = SqlServerSql.Command(
            connection,
            transaction,
            $"SELECT input, result FROM {_table} WHERE scope_key = @s AND operation = @o AND operation_id = @i"
        );
        SqlServerSql.Add(read, "s", key.Scope);
        SqlServerSql.Add(read, "o", key.Operation);
        SqlServerSql.Add(read, "i", key.OperationId);
        await using var reader = await read.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return new(null);
        if (reader.GetString(0) != input)
            throw new InvalidOperationException("Receipt conflict.");
        return new(reader.GetString(1));
    }

    public async Task RetainAsync(DbTransaction transaction, ReceiptKey key, string input, string result)
    {
        var connection = SqlServerSql.RequireConnection(transaction);
        await using var insert = SqlServerSql.Command(
            connection,
            transaction,
            $"INSERT INTO {_table} VALUES (@s, @o, @i, @input, @result)"
        );
        SqlServerSql.Add(insert, "s", key.Scope);
        SqlServerSql.Add(insert, "o", key.Operation);
        SqlServerSql.Add(insert, "i", key.OperationId);
        SqlServerSql.Add(insert, "input", input);
        SqlServerSql.Add(insert, "result", result);
        await insert.ExecuteNonQueryAsync();
    }

    // sp_getapplock resources are at most 255 characters: hash the full key.
    private string Resource(ReceiptKey key) =>
        "gloaming-receipt:"
        + Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    $"{_identity.Schema}\0{_identity.Name}\0{key.Scope}\0{key.Operation}\0{key.OperationId:D}"
                )
            )
        );
}
