using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Private shared native mapping/SQL support, not a provider dialect or public claim protocol.
internal sealed class PostgresInboxStorage
{
    private readonly DbContext database;
    internal string Table { get; }

    internal PostgresInboxStorage(DbContext database)
    {
        if (database.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
            throw new InvalidOperationException(
                "This inbox implementation requires native Npgsql EF PostgreSQL."
            );

        var entity = database.Model.FindEntityType(typeof(InboxMessageRecord));
        if (
            entity?.FindAnnotation(PostgresInboxModelExtensions.Annotation)?.Value
                is not PostgresInboxModelExtensions.Provider
            || entity.GetTableName() is not { } table
            || entity.GetSchema() is not { } schema
        )
            throw new InvalidOperationException(
                "ConfigurePostgresInbox must register the provided record and explicit schema/table."
            );

        // Unlike the occurrence, contribution and recurrence tables, the inbox accepts consumer
        // query filters, including tenant ownership of its tenant key: its native SQL operations
        // ignore them and dead-letter reads respect them.
        PostgresProvidedTable.RequireMapping<InboxMessageRecord>(
            database,
            nameof(PostgresInboxModelExtensions.ConfigurePostgresInbox),
            model => model.ConfigurePostgresInbox(schema, table),
            nameof(InboxMessageRecord.TenantKey)
        );

        this.database = database;
        Table = database.GetService<ISqlGenerationHelper>().DelimitIdentifier(table, schema);
    }

    internal void RequireFreshContext()
    {
        if (
            database.Database.CurrentTransaction is not null
            || Transaction.Current is not null
            || database.Database.GetEnlistedTransaction() is not null
            || database.ChangeTracker.Entries().Any()
        )
            throw new InvalidOperationException(
                "Inbox processing/recovery/retention requires a fresh context without tracked entities or native/ambient/enlisted transactions."
            );
    }

    internal DbCommand Command(IDbContextTransaction transaction, string sql) =>
        PostgresCommands.Create(database, transaction, sql);

    internal sealed record LockedDelivery(
        string ProducerKey,
        Guid MessageId,
        long FailureCount,
        long FailuresSinceRedrive
    );

    // Lock the delivery identity before reading its envelope. A retained row that the current
    // reader cannot materialize then remains inside failure accounting instead of being
    // selected first again after every rollback. The stable statement clock bounds the pending
    // index scan; volatile clock_timestamp() would read every delayed entry of the subscription
    // on an idle poll.
    internal async Task<LockedDelivery?> LockNextAsync(
        IDbContextTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            $"""
            SELECT producer_key, message_id, failure_count, failures_since_redrive
            FROM {Table}
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= statement_timestamp()
            ORDER BY available_at, received_at, producer_key, message_id
            FOR UPDATE SKIP LOCKED LIMIT 1
            """
        );
        PostgresCommands.Parameter(command, "subscription", subscriptionKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new LockedDelivery(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.GetInt64(2),
            reader.GetInt64(3)
        );
    }

    internal sealed record RetainedEnvelope(
        string MessageName,
        int SchemaVersion,
        string Json,
        string? TenantKey,
        string? CorrelationId,
        string? CausationId,
        string? TraceParent,
        string? TraceState
    )
    {
        internal IncomingMessage Decode(LockedDelivery locked)
        {
            using var payload = JsonDocument.Parse(Json);
            return new IncomingMessage(
                locked.MessageId,
                locked.ProducerKey,
                MessageName,
                SchemaVersion,
                payload.RootElement,
                TenantKey,
                CorrelationId,
                CausationId,
                TraceParent,
                TraceState
            );
        }
    }

    internal async Task<RetainedEnvelope> ReadLockedAsync(
        IDbContextTransaction transaction,
        string subscriptionKey,
        LockedDelivery locked,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            $"""
            SELECT message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
            FROM {Table}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
            """
        );
        IdentityParameters(command, subscriptionKey, locked.ProducerKey, locked.MessageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new DbUpdateConcurrencyException(
                "The locked inbox delivery disappeared before its envelope was read."
            );

        return new RetainedEnvelope(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7)
        );
    }

    internal async Task CompleteAsync(
        IDbContextTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            $"""
            UPDATE {Table} SET processed_at = clock_timestamp(), revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, message);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DbUpdateConcurrencyException(
                "The locked inbox delivery disappeared or completed outside its supported lifecycle."
            );
    }

    internal async Task RecordFailureAsync(
        IDbContextTransaction transaction,
        string subscriptionKey,
        LockedDelivery delivery,
        InboxFailureDecision decision,
        CancellationToken cancellationToken
    )
    {
        var failure = FailureAccounting.Normalize(decision);

        await using var command = Command(
            transaction,
            $"""
            UPDATE {Table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = clock_timestamp(), last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN clock_timestamp() ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE clock_timestamp() + @delay END
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, delivery.ProducerKey, delivery.MessageId);
        failure.AddParameters(command);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DbUpdateConcurrencyException(
                "The locked inbox delivery left its supported lifecycle before failure accounting."
            );
    }

    internal static void EnvelopeParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    )
    {
        IdentityParameters(command, subscriptionKey, message);
        PostgresCommands.Parameter(command, "name", message.MessageName);
        PostgresCommands.Parameter(command, "schema", message.SchemaVersion);
        PostgresCommands.Parameter(command, "payload", message.Payload.GetRawText());
        PostgresCommands.Parameter(command, "tenant", message.TenantKey);
        PostgresCommands.Parameter(command, "correlation", message.CorrelationId);
        PostgresCommands.Parameter(command, "causation", message.CausationId);
        PostgresCommands.Parameter(command, "traceParent", message.TraceParent);
        PostgresCommands.Parameter(command, "traceState", message.TraceState);
    }

    private static void IdentityParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    ) => IdentityParameters(command, subscriptionKey, message.ProducerKey, message.MessageId);

    private static void IdentityParameters(
        DbCommand command,
        string subscriptionKey,
        string producerKey,
        Guid messageId
    )
    {
        PostgresCommands.Parameter(command, "subscription", subscriptionKey);
        PostgresCommands.Parameter(command, "producer", producerKey);
        PostgresCommands.Parameter(command, "id", messageId);
    }
}
