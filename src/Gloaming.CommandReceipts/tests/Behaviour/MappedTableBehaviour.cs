using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gloaming.CommandReceipts.Behaviour;

// The mapping of the receipt table and the store's DDL text describe the same table. The
// verification finds what the mapping lacks; the catalog comparison also finds what it has in
// addition, and compares names.
public abstract class MappedTableBehaviour(MappedTableHarness harness)
{
    private const string Table = "results";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The consumer's snapshot stores these names, so a line changes only in its second half, when a
    // column is renamed.
    [Fact]
    public void MappedTable_InTheModel_HasTheNamesThatSnapshotsStore()
    {
        using var context = MappingContext.Create(harness, MapTable);
        var entity = Assert.Single(DesignTimeModel(context).GetEntityTypes());

        Assert.Equal(
            [
                $"Gloaming.CommandReceipt:{harness.Schema}.{Table}",
                "ScopeKey scope_key",
                "Operation operation",
                "OperationId operation_id",
                "FormatVersion format_version",
                "Input input",
                "Result result",
                "RetainedAt retained_at",
            ],
            entity
                .GetProperties()
                .Select(property => $"{property.Name} {property.GetColumnName()}")
                .Prepend(entity.Name)
        );
    }

    // The mapping package can't take the default from the store.
    [Fact]
    public void MappedTable_WithoutATableName_HasTheDefaultNameOfTheStore()
    {
        using var context = MappingContext.Create(harness, model =>
            harness.Map(model, harness.Schema)
        );
        var entity = Assert.Single(DesignTimeModel(context).GetEntityTypes());

        Assert.Equal(
            harness.Store(harness.Schema, entity.GetTableName()!).CreateTableSql(),
            harness.Store(harness.Schema).CreateTableSql()
        );
    }

    // The store and the mapping check the names each in a package of their own.
    [Fact]
    public void Name_BlankWithNulOrOverTheDatabasesLimit_IsRejectedByTheStoreAndTheMapping()
    {
        string[] names = ["", "   ", "\t\u00A0", "a\0b", .. harness.NamesOverTheLimit];
        Assert.All(names, name =>
        {
            Assert.Throws<ArgumentException>("schema", () => harness.Store(name, Table));
            Assert.Throws<ArgumentException>("table", () => harness.Store(harness.Schema, name));

            Assert.Throws<ArgumentException>("schema", () => harness.Map(new(), name, Table));
            Assert.Throws<ArgumentException>("table", () =>
                harness.Map(new(), harness.Schema, name)
            );
        });
    }

    [Fact]
    public void Name_AtTheDatabasesLimitOrHardToQuote_IsKeptWholeAsSchemaAndTable()
    {
        Assert.NotEmpty(harness.TableNames);
        Assert.All(harness.TableNames, name =>
        {
            string quoted = harness.Database.Quote(name);
            Assert.Contains(
                $"{quoted}.{quoted}",
                harness.Store(name, name).CreateTableSql(),
                StringComparison.Ordinal
            );
        });
    }

    [Fact]
    public async Task MappedTable_CreatedByAMigration_HasExactlyTheCatalogOfTheDdlText()
    {
        await using var connection = await DatabaseAsync();
        Assert.NotEmpty(harness.TableNames);
        foreach (string table in harness.TableNames.Prepend(Table))
        {
            await ExecuteAsync(connection, harness.Store(harness.Schema, table).CreateTableSql());
            string[] written = await CatalogAsync(connection);
            await ExecuteAsync(
                connection,
                $"DROP TABLE {harness.Database.Table(harness.Schema, table)}"
            );

            await MigrateAsync(connection, null, model =>
                harness.Map(model, harness.Schema, table)
            );

            Assert.Equal(written, await CatalogAsync(connection));
            await ExecuteAsync(
                connection,
                $"DROP TABLE {harness.Database.Table(harness.Schema, table)}"
            );
        }
    }

    [Fact]
    public void MappedTable_MappedTwice_GivesTheSameMigration()
    {
        Assert.Equal(
            MigrationSql(MapTable),
            MigrationSql(model =>
            {
                MapTable(model);
                MapTable(model);
            })
        );
    }

    [Fact]
    public void MappedTable_InAContextWithConventionsForItsTypes_GivesTheSameMigration()
    {
        Assert.Equal(MigrationSql(MapTable), MigrationSql(MapTable, conventions =>
            {
                conventions
                    .Properties<string>()
                    .UseCollation("another")
                    .HaveMaxLength(200)
                    .AreUnicode(false)
                    .AreFixedLength()
                    .HaveColumnType("another");
                conventions
                    .Properties<Guid>()
                    .HaveConversion<string>()
                    .HaveMaxLength(200)
                    .HaveColumnType("another");
                conventions
                    .Properties<int>()
                    .HaveConversion<string>()
                    .HavePrecision(9, 1)
                    .HaveColumnType("another");
            }));
    }

    // The mapping guide's steps for an application that has the table. An older release, which
    // names one column differently and has another check, wrote it as DDL text. The application then
    // maps it and empties the first migration, which leaves that release's model as the snapshot and
    // runs nothing.
    [Fact]
    public async Task MappedTable_AddedAfterTheDdlTextCreatedIt_IsAlteredWithItsRowsByTheNextMigration()
    {
        await using var connection = await DatabaseAsync();
        var store = harness.Store(harness.Schema, Table);
        string older = store
            .CreateTableSql()
            .Replace("input", "request", StringComparison.Ordinal)
            .Replace("format_version > 0", "format_version >= 0", StringComparison.Ordinal);
        await ExecuteAsync(connection, older);
        await ExecuteAsync(
            connection,
            $"""
            INSERT INTO {harness.Database.Table(harness.Schema, Table)}
                (scope_key, operation, operation_id, format_version, request, result)
            VALUES ('tenant', 'publish', '0af76519-16cd-43dd-8448-eb211c80319c', 1, 'in', 'out')
            """
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.VerifyTableAsync(connection, store, Token)
        );

        await MigrateAsync(
            connection,
            snapshot =>
            {
                MapTable(snapshot);
                var row = snapshot.Entity($"Gloaming.CommandReceipt:{harness.Schema}.{Table}");
                row.Property("Input").HasColumnName("request");
                var check = row
                    .Metadata.GetCheckConstraints()
                    .Single(check => check.Sql == "format_version > 0");
                row.Metadata.RemoveCheckConstraint(check.ModelName);
                row.ToTable(table =>
                    table.HasCheckConstraint(check.ModelName, "format_version >= 0")
                );
            },
            MapTable
        );

        await harness.VerifyTableAsync(connection, store, Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var key = new CommandReceiptKey(
            "tenant",
            "publish",
            Guid.Parse("0af76519-16cd-43dd-8448-eb211c80319c")
        );
        Assert.Equal(
            new CommandReceiptContent(1, "out"),
            await store.AcquireAsync(transaction, key, "in", Token)
        );
    }

    [Fact]
    public async Task Receipt_InATableCreatedByAMigration_IsReplayedForEqualInputAndConflictsForOther()
    {
        await using var connection = await DatabaseAsync();
        await MigrateAsync(connection, null, MapTable);
        var store = harness.Store(harness.Schema, Table);
        var key = new CommandReceiptKey("tenant", "publish", Guid.NewGuid());
        var result = new CommandReceiptContent(1, "result");

        await using (var first = await connection.BeginTransactionAsync(Token))
        {
            Assert.Null(await store.AcquireAsync(first, key, "input", Token));
            await store.RetainAsync(first, key, "input", result, Token);
            await first.CommitAsync(Token);
        }

        await using var second = await connection.BeginTransactionAsync(Token);
        Assert.Equal(result, await store.AcquireAsync(second, key, "input", Token));
        await Assert.ThrowsAsync<CommandReceiptConflictException>(() =>
            store.AcquireAsync(second, key, "changed", Token)
        );
    }

    private void MapTable(ModelBuilder model) => harness.Map(model, harness.Schema, Table);

    private string MigrationSql(
        Action<ModelBuilder> configure,
        Action<ModelConfigurationBuilder>? conventions = null
    )
    {
        using var context = MappingContext.Create(harness, configure, conventions);
        return context.Database.GenerateCreateScript();
    }

    // The operations that EF's differ finds between two models, or between none and one, are what
    // `dotnet ef migrations add` writes into a migration.
    private async Task MigrateAsync(
        DbConnection connection,
        Action<ModelBuilder>? snapshot,
        Action<ModelBuilder> configure
    )
    {
        using var older = snapshot is null ? null : MappingContext.Create(harness, snapshot);
        using var newer = MappingContext.Create(harness, configure);
        var target = DesignTimeModel(newer);
        var operations = newer
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(
                older is null ? null : DesignTimeModel(older).GetRelationalModel(),
                target.GetRelationalModel()
            );

        foreach (
            var step in newer.GetService<IMigrationsSqlGenerator>().Generate(operations, target)
        )
            await ExecuteAsync(connection, step.CommandText);
    }

    private static IModel DesignTimeModel(DbContext context) =>
        context.GetService<IDesignTimeModel>().Model;

    private async Task<DbConnection> DatabaseAsync()
    {
        var connection = harness.Database.Connect(
            await harness.Database.CreateDatabaseAsync(Token)
        );
        await connection.OpenAsync(Token);
        await ExecuteAsync(connection, harness.CreateSchemaSql);
        return connection;
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private async Task<string[]> CatalogAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = harness.CatalogSql;
        await using var reader = await command.ExecuteReaderAsync(Token);
        var entries = new List<string>();
        do
        {
            while (await reader.ReadAsync(Token))
            {
                var fields = new object[reader.FieldCount];
                reader.GetValues(fields);
                entries.Add(string.Join(' ', fields));
            }
        } while (await reader.NextResultAsync(Token));

        Assert.NotEmpty(entries);
        return [.. entries.Order(StringComparer.Ordinal)];
    }
}
