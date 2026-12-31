using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server backlog reads of one due-intent table.</summary>
/// <remarks>
/// Calls <see cref="SqlServerDueIntentDiagnostics.ReadBacklogAsync"/> with its table, so that the calling code names
/// neither the table nor the database. Construct it directly or register it with
/// <see cref="SqlServerDueIntentServiceCollectionExtensions.AddSqlServerDueIntentBacklog{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqlServerDueIntentBacklog<TStore> : IDueIntentBacklog<TStore>
{
    private readonly StorageTable _table;

    /// <summary>Binds the operation to one due-intent table without opening a connection.</summary>
    /// <param name="table">The due-intent table.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    public SqlServerDueIntentBacklog(StorageTable table)
    {
        // Quoting checks the names.
        SqlServerSql.Quote(table);
        _table = table;
    }

    /// <inheritdoc />
    public Task<DueIntentBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    ) => SqlServerDueIntentDiagnostics.ReadBacklogAsync(transaction, _table, cancellationToken);
}
