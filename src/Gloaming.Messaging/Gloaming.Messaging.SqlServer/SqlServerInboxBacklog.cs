using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server backlog reads of one inbox table.</summary>
/// <remarks>
/// Calls <see cref="SqlServerInboxDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqlServerInboxBacklog<TStore> : IInboxBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public SqlServerInboxBacklog(StorageTable table)
    {
        // Quoting checks the names.
        SqlServerSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<InboxBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    ) => SqlServerInboxDiagnostics.ReadBacklogAsync(transaction, _table, cancellationToken);
}
