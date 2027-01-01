using System.Data;
using System.Data.Common;
using System.Transactions;
using Gloaming.AdoNet.StorageAuthoring;

namespace Gloaming.StorageVerification.StorageAuthoring;

/// <summary>Compares a live table with the table that a storage package's DDL text
/// creates.</summary>
/// <remarks>
/// <para>
/// The sequence, the comparison and its wording are the same on every database and live here; each
/// database package derives a sealed class whose protected steps read that database's catalog.
/// </para>
/// <para>
/// A verification compares with the DDL text only and does not read an optional EF mapping of the
/// table: the text runs against a temporary table, the database describes both, and the transaction
/// is never committed, so nothing is left behind.
/// </para>
/// <para>
/// It looks from the text to the live table. What the live table has in addition is accepted, except
/// a column that is <c>NOT NULL</c>, has no default and is not one that the database fills itself.
/// </para>
/// <para>
/// Gloaming's database packages derive this class; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
public abstract class TableVerification : IStorageVerification
{
    private readonly string _schema;
    private readonly string _table;
    private readonly string _createExpectedSql;
    private readonly string _expectedSchema;
    private readonly string _expectedTable;

    /// <summary>Names the live table and the DDL text to compare it with.</summary>
    /// <param name="capability">What the table stores, such as <c>outbox</c>, for
    /// <see cref="Name"/>.</param>
    /// <param name="schema">The live table's schema.</param>
    /// <param name="table">The live table's name.</param>
    /// <param name="createExpectedSql">The DDL text, written for the temporary table and any other
    /// temporary table that it references.</param>
    /// <param name="expectedSchema">The temporary table's schema.</param>
    /// <param name="expectedTable">The temporary table's name.</param>
    /// <exception cref="ArgumentException">An argument is null or blank.</exception>
    protected TableVerification(
        string capability,
        string schema,
        string table,
        string createExpectedSql,
        string expectedSchema,
        string expectedTable
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(createExpectedSql);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedTable);

        _schema = schema;
        _table = table;
        _createExpectedSql = createExpectedSql;
        _expectedSchema = expectedSchema;
        _expectedTable = expectedTable;
        Name = $"{capability} table {schema}.{table}";
    }

    /// <inheritdoc/>
    public string Name { get; }

    /// <summary>The columns that the DDL text leaves nullable and an application may make
    /// <c>NOT NULL</c>.</summary>
    /// <remarks>There are none by default.</remarks>
    public IReadOnlyList<string> TightenableColumns { get; init; } = [];

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> FindDifferencesAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (Transaction.Current is not null)
            throw new InvalidOperationException(
                "Table verification requires a connection without an ambient transaction; it begins its own."
            );

        // Never committed, so the temporary table ends with it.
        await using var transaction = await BeginAsync(connection, cancellationToken);
        await using (var create = CreateCommand(transaction, _createExpectedSql))
            await DriverCallCancellation.ExecuteNonQueryAsync(create, cancellationToken);

        var expected = await ReadAsync(
            transaction,
            _expectedSchema,
            _expectedTable,
            cancellationToken
        );
        if (expected.Columns.Count == 0)
            throw new InvalidOperationException(
                $"The temporary table to compare the {Name} with could not be read."
            );

        var live = await ReadAsync(transaction, _schema, _table, cancellationToken);
        return [.. expected.Differences(live, TightenableColumns)];
    }

    /// <summary>Begins the transaction that is never committed.</summary>
    /// <remarks>The default begins one at the driver's default isolation level. A connection on
    /// which a transaction is open must be refused, also one that the caller began with SQL text,
    /// because the rollback at the end would undo the caller's work. The default leaves that to the
    /// driver: a database whose driver doesn't notice such a transaction overrides this
    /// step.</remarks>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="cancellationToken">Cancels the statements.</param>
    /// <returns>The transaction, which the caller of this step disposes.</returns>
    /// <exception cref="InvalidOperationException">The connection is not open, has a transaction or
    /// cannot create a temporary table; the message names what is missing.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    protected virtual async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);

        try
        {
            return await DriverCallCancellation.AwaitAndTranslateAsync(
                BeginDriverAsync(),
                cancellationToken
            );
        }
        catch (InvalidOperationException refusal)
        {
            throw new InvalidOperationException(
                "Table verification requires an open connection without a transaction; it begins its own.",
                refusal
            );
        }

        async Task<DbTransaction> BeginDriverAsync() =>
            await connection.BeginTransactionAsync(cancellationToken);
    }

    /// <summary>Builds the command that describes one table, live or temporary, in two result
    /// sets.</summary>
    /// <remarks>
    /// <para>
    /// The first set has one row per column and none if there is no such table: the name, the type
    /// with its length and collation, whether it allows null, its default or null, whether the
    /// database fills the column itself, and what makes its <c>NOT NULL</c> ineffective with what to
    /// do about it, or null.
    /// </para>
    /// <para>
    /// The second set has one row per key, check, index or table option: its kind, its definition
    /// without its name, and what makes it ineffective with what to do about it, or null. Both
    /// tables render an equal definition as equal text.
    /// </para>
    /// <para>
    /// The caller of this step compares exactly, so a description writes a column that the database
    /// holds equal to one of the expected table's as it writes that one. Two names are equal when
    /// the database takes one for the other in a statement. How a database package finds the names
    /// in the text of a check or an index filter is in that package's own remarks. The temporary
    /// table exists when either table is described.
    /// </para>
    /// </remarks>
    /// <param name="transaction">The transaction from <see cref="BeginAsync"/>.</param>
    /// <param name="schema">The table's schema.</param>
    /// <param name="table">The table's name.</param>
    /// <param name="cancellationToken">Cancels the statements that this step issues itself.</param>
    /// <returns>The command, which the caller of this step disposes.</returns>
    /// <exception cref="InvalidOperationException">The login cannot read part of the description;
    /// the message names the missing right.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled while the step ran a
    /// statement of its own.</exception>
    protected abstract Task<DbCommand> DescribeAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    );

    /// <summary>Creates a command on the transaction.</summary>
    /// <remarks>It sets no timeout, so the connection's default applies.</remarks>
    /// <param name="transaction">The transaction from <see cref="BeginAsync"/>.</param>
    /// <param name="sql">The command's text.</param>
    /// <returns>The command, which the caller disposes.</returns>
    protected static DbCommand CreateCommand(DbTransaction transaction, string sql)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    /// <summary>Adds a text parameter to a command.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter's name, without a prefix.</param>
    /// <param name="value">The value, or null.</param>
    protected static void AddParameter(DbCommand command, string name, string? value)
    {
        ArgumentNullException.ThrowIfNull(command);

        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = value ?? (object)DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private async Task<TableShape> ReadAsync(
        DbTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        await using var command = await DescribeAsync(
            transaction,
            schema,
            table,
            cancellationToken
        );
        var description = await DriverRows.ReadSetsAsync(
            command,
            column => new TableShape.Column(
                column.GetString(0),
                column.GetString(1),
                column.GetBoolean(2),
                column.IsDBNull(3) ? null : column.GetString(3),
                column.GetBoolean(4),
                column.IsDBNull(5) ? null : column.GetString(5)
            ),
            part => new TableShape.Part(
                part.GetString(0),
                part.GetString(1),
                part.IsDBNull(2) ? null : part.GetString(2)
            ),
            cancellationToken
        );
        return new(description.First, description.Second);
    }
}
