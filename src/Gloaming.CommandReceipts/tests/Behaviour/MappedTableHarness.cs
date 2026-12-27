using System.Data.Common;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.Behaviour;

// What one database supplies to MappedTableBehaviour: its mapping method, its store and its
// catalog.
public abstract class MappedTableHarness(TestDatabase database)
{
    public TestDatabase Database => database;

    // The schema of every mapped table, and the statement that creates it where the DDL text needs
    // it to exist.
    public abstract string Schema { get; }

    public virtual string CreateSchemaSql => "SELECT 1";

    // Names that this database's quoting and length rules make hard, beside a plain one; where it
    // has a length limit, one at the limit.
    public abstract IReadOnlyList<string> TableNames { get; }

    // Names just over the database's identifier limit; none where it has no limit.
    public abstract IReadOnlyList<string> NamesOverTheLimit { get; }

    // The mapping method, and the same without a table name.
    public abstract ModelBuilder Map(ModelBuilder model, string schema, string table);

    public abstract ModelBuilder Map(ModelBuilder model, string schema);

    // The options that the package README asks for, beside the provider.
    public virtual void Configure(DbContextOptionsBuilder options) { }

    // The store's constructor, and the same without a table name.
    public abstract CommandReceiptStore Store(string schema, string table);

    public abstract CommandReceiptStore Store(string schema);

    public abstract Task VerifyTableAsync(
        DbConnection connection,
        CommandReceiptStore store,
        CancellationToken cancellationToken
    );

    // Queries of one row for each table, column, constraint and index of the schema, with what the
    // database stores of each, a column's position included.
    public abstract string CatalogSql { get; }
}
