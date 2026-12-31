using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Json;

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
    private readonly string _table;
    private readonly int _maxPayloadBytes;

    /// <summary>Binds enqueue to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// enqueue refuses a larger one.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    public SqliteOutbox(StorageTable table, int maxPayloadBytes = JsonAdmission.DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _table = SqliteSql.Quote(table);
        _maxPayloadBytes = maxPayloadBytes;
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        Admit(message);
        DriverTransaction.RequireOpen(transaction, "Enqueue");

        await using var insert = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {_table}
              (message_id, route_key, message_name, schema_version, payload, tenant_key,
               correlation_id, causation_id, trace_parent, trace_state, attempts)
            VALUES (@id, @route, @name, @schema, json(@payload), @tenant,
                    @correlation, @causation, @traceParent, @traceState, 0)
            """
        );
        SqliteSql.EnvelopeParameters(insert, message);
        await DatabaseCancellation.ExecuteNonQueryAsync(insert, cancellationToken);
    }

    /// <inheritdoc />
    public void Admit(OutgoingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        JsonAdmission.AdmitSize(message.Payload, "message payload", _maxPayloadBytes);
    }
}
