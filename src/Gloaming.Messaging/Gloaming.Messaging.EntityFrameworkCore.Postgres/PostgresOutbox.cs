using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>PostgreSQL enqueue into the outbox table a context maps with <c>ConfigurePostgresOutbox</c>.</summary>
/// <remarks>Inserts at once on the caller's transaction; no change tracker, registry or save guard is
/// involved. The context supplies only the table name and command timeout, so the transaction need not be
/// the context's. Construct it directly or register it with <c>AddPostgresOutbox</c>.</remarks>
/// <typeparam name="TDbContext">The Npgsql context that maps the outbox, also the store key.</typeparam>
public sealed class PostgresOutbox<TDbContext> : IOutbox<TDbContext>
    where TDbContext : DbContext
{
    private readonly PostgresOutboxStorage storage;

    /// <summary>Validates the context's outbox mapping without opening a connection.</summary>
    /// <param name="database">A context that maps the outbox with <c>ConfigurePostgresOutbox</c>.</param>
    /// <exception cref="InvalidOperationException">The context is not Npgsql or its outbox mapping differs
    /// from <c>ConfigurePostgresOutbox</c>.</exception>
    public PostgresOutbox(TDbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);
        storage = new(database);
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
        PostgresCommands.RequireTransaction(transaction, "Enqueue", readCommitted: false);

        await using var insert = storage.Command(
            transaction,
            $"""
            INSERT INTO {storage.Table}
              (message_id, destination, message_name, schema_version, payload, tenant_key,
               correlation_id, causation_id, trace_parent, trace_state, attempts)
            VALUES (@id, @route, @name, @schema, CAST(@payload AS jsonb), @tenant,
                    @correlation, @causation, @traceParent, @traceState, 0)
            """
        );
        PostgresCommands.Parameter(insert, "id", message.MessageId);
        PostgresCommands.Parameter(insert, "route", message.RouteKey);
        PostgresCommands.Parameter(insert, "name", message.MessageName);
        PostgresCommands.Parameter(insert, "schema", message.SchemaVersion);
        PostgresCommands.Parameter(insert, "payload", message.Payload.GetRawText());
        PostgresCommands.Parameter(insert, "tenant", message.TenantKey);
        PostgresCommands.Parameter(insert, "correlation", message.CorrelationId);
        PostgresCommands.Parameter(insert, "causation", message.CausationId);
        PostgresCommands.Parameter(insert, "traceParent", message.TraceParent);
        PostgresCommands.Parameter(insert, "traceState", message.TraceState);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }
}
