using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server backlog reads of one outbox table.</summary>
/// <remarks>
/// Calls <see cref="SqlServerOutboxDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqlServerOutboxBacklog<TStore> : IOutboxBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one outbox table without opening a connection.</summary>
    /// <param name="table">The outbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public SqlServerOutboxBacklog(StorageTable table)
    {
        // Quoting checks the names.
        SqlServerSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<OutboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        string routeKey,
        CancellationToken cancellationToken = default
    ) =>
        SqlServerOutboxDiagnostics.ReadBacklogAsync(
            transaction,
            _table,
            routeKey,
            cancellationToken
        );
}
