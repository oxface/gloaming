using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server enqueue into one outbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts at once on the transaction passed to <see cref="EnqueueAsync"/>; no change tracker, registry
/// or save guard is involved. A Dapper or ADO.NET caller passes its own transaction; an EF caller
/// begins its transaction through the context and passes <c>GetDbTransaction()</c>. The object holds
/// only the table identity and opens no connection, so it can be constructed directly or registered
/// with <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutbox{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqlServerOutbox<TStore> : IOutbox<TStore>
{
    private readonly string table;
    private readonly int maximumPayloadBytes;

    /// <summary>Binds enqueue to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// enqueue refuses a larger one.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public SqlServerOutbox(
        StorageTable table,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);

        this.table = SqlServerSql.Quote(table);
        this.maximumPayloadBytes = maximumPayloadBytes;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The message's route key is longer than 200 characters; the
    /// parameter name is <c>message</c>.</exception>
    public async Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(message);
        SqlServerSql.RequireKey(message.RouteKey, nameof(message));
        JsonAdmission.AdmitSize(message.Payload, "message payload", maximumPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();
        SqlServerSql.RequireTransaction(transaction, "Enqueue", readCommitted: false);

        await using var insert = SqlServerSql.Command(
            transaction,
            $"""
            INSERT INTO {table}
              (message_id, destination, message_name, schema_version, payload, tenant_key,
               correlation_id, causation_id, trace_parent, trace_state, attempts)
            VALUES (@id, @route, @name, @schema, @payload, @tenant,
                    @correlation, @causation, @traceParent, @traceState, 0)
            """
        );
        SqlServerSql.Parameter(insert, "id", message.MessageId);
        SqlServerSql.Parameter(insert, "route", message.RouteKey);
        SqlServerSql.Parameter(insert, "name", message.MessageName);
        SqlServerSql.Parameter(insert, "schema", message.SchemaVersion);
        SqlServerSql.Parameter(insert, "payload", message.Payload.GetRawText());
        SqlServerSql.Parameter(insert, "tenant", message.TenantKey);
        SqlServerSql.Parameter(insert, "correlation", message.CorrelationId);
        SqlServerSql.Parameter(insert, "causation", message.CausationId);
        SqlServerSql.Parameter(insert, "traceParent", message.TraceParent);
        SqlServerSql.Parameter(insert, "traceState", message.TraceState);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
