using System.Data.Common;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.MappingBehaviour;

// What one database supplies to MappedTableBehaviour: the tables of its storage package, their
// mappings and its catalog.
public abstract class MappedTableHarness(TestDatabase database)
{
    public TestDatabase Database => database;

    // The schema of every mapped table. The first migration creates it.
    public abstract string Schema { get; }

    // Every DDL text of the storage package that has a mapping.
    public abstract IReadOnlyList<MappedDdl> Tables { get; }

    // Table names that this database's quoting and length rules make hard, beside a plain one.
    public abstract IReadOnlyList<string> TableNames { get; }

    // Tables whose schema or name this database would refuse or change.
    public abstract IReadOnlyList<StorageTable> RejectedTables { get; }

    // The options that the package README asks for, beside the provider.
    protected virtual void Configure(DbContextOptionsBuilder options) { }

    // The settings of this database's provider that a consumer can give every property of a model.
    public virtual void ConfigureEveryProperty(ModelBuilder model) { }

    // One line for each table, column, constraint and index of the schema, with what the database
    // stores of each. The order of the columns is left out: EF sorts them by name, and Gloaming's
    // SQL names each one.
    public abstract Task<IReadOnlyList<string>> CatalogAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    );

    // An open connection to an empty database of its own.
    public virtual async Task<DbConnection> DatabaseAsync(CancellationToken cancellationToken)
    {
        var connection = database.Connect(await database.CreateDatabaseAsync(cancellationToken));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    internal MappingContext Context(
        Action<ModelBuilder> configure,
        Action<ModelConfigurationBuilder>? conventions = null
    ) =>
        MappingContext.Create(
            options =>
            {
                database.Use(options, database.UnreachableConnection);
                Configure(options);
            },
            configure,
            conventions
        );

    // Every row of the queries, each on one line.
    protected static async Task<IReadOnlyList<string>> RowsAsync(
        DbConnection connection,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<string>();
        do
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var fields = new object[reader.FieldCount];
                reader.GetValues(fields);
                rows.Add(string.Join(' ', fields));
            }
        } while (await reader.NextResultAsync(cancellationToken));

        return rows;
    }
}
