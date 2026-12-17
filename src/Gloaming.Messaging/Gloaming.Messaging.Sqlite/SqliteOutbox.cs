using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite enqueue into one outbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts at once on the transaction passed to <see cref="EnqueueAsync"/>; no change tracker, registry
/// or save guard is involved. The insert is a write, so it takes the database write lock if the
/// transaction doesn't hold it yet. The object holds only the table identity and opens no connection,
/// so it can be constructed directly or registered with
/// <see cref="SqliteOutboxServiceCollectionExtensions.AddSqliteOutbox{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqliteOutbox<TStore> : IOutbox<TStore>
{
    private readonly string table;

    /// <summary>Binds enqueue to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateOutboxTableSql"/>.</param>
    public SqliteOutbox(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        this.table = SqliteSql.Quote(table);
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
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, "Enqueue");

        await using var insert = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {table}
              (message_id, destination, message_name, schema_version, payload, tenant_key,
               correlation_id, causation_id, trace_parent, trace_state, attempts)
            VALUES (@id, @route, @name, @schema, json(@payload), @tenant,
                    @correlation, @causation, @traceParent, @traceState, 0)
            """
        );
        SqliteSql.Parameter(insert, "id", message.MessageId);
        SqliteSql.Parameter(insert, "route", message.RouteKey);
        SqliteSql.Parameter(insert, "name", message.MessageName);
        SqliteSql.Parameter(insert, "schema", message.SchemaVersion);
        SqliteSql.Parameter(insert, "payload", message.Payload.GetRawText());
        SqliteSql.Parameter(insert, "tenant", message.TenantKey);
        SqliteSql.Parameter(insert, "correlation", message.CorrelationId);
        SqliteSql.Parameter(insert, "causation", message.CausationId);
        SqliteSql.Parameter(insert, "traceParent", message.TraceParent);
        SqliteSql.Parameter(insert, "traceState", message.TraceState);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
