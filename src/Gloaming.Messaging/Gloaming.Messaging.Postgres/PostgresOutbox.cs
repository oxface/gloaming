using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL enqueue into one outbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts at once on the transaction passed to <see cref="EnqueueAsync"/>; no change tracker, registry
/// or save guard is involved. A Dapper or ADO.NET caller passes its own transaction; an EF caller
/// begins its transaction through the context and passes <c>GetDbTransaction()</c>. The object holds
/// only the table identity and opens no connection, so it can be constructed directly or registered
/// with <see cref="PostgresOutboxServiceCollectionExtensions.AddPostgresOutbox{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class PostgresOutbox<TStore> : IOutbox<TStore>
{
    private readonly string table;
    private readonly int maximumPayloadBytes;

    /// <summary>Binds enqueue to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// enqueue refuses a larger one.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public PostgresOutbox(
        StorageTable table,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);

        this.table = PostgresSql.Quote(table);
        this.maximumPayloadBytes = maximumPayloadBytes;
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(message);
        JsonAdmission.AdmitSize(message.Payload, "message payload", maximumPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresSql.RequireTransaction(transaction, "Enqueue", readCommitted: false);

        await using var insert = PostgresSql.Command(
            transaction,
            $"""
            INSERT INTO {table}
              (message_id, destination, message_name, schema_version, payload, tenant_key,
               correlation_id, causation_id, trace_parent, trace_state, attempts)
            VALUES (@id, @route, @name, @schema, CAST(@payload AS jsonb), @tenant,
                    @correlation, @causation, @traceParent, @traceState, 0)
            """
        );
        PostgresSql.Parameter(insert, "id", message.MessageId);
        PostgresSql.Parameter(insert, "route", message.RouteKey);
        PostgresSql.Parameter(insert, "name", message.MessageName);
        PostgresSql.Parameter(insert, "schema", message.SchemaVersion);
        PostgresSql.Parameter(insert, "payload", message.Payload.GetRawText());
        PostgresSql.Parameter(insert, "tenant", message.TenantKey);
        PostgresSql.Parameter(insert, "correlation", message.CorrelationId);
        PostgresSql.Parameter(insert, "causation", message.CausationId);
        PostgresSql.Parameter(insert, "traceParent", message.TraceParent);
        PostgresSql.Parameter(insert, "traceState", message.TraceState);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
