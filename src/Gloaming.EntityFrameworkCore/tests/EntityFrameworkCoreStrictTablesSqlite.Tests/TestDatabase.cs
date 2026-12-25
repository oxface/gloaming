using Gloaming.EntityFrameworkCore.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.StrictTablesSqlite.Tests;

// One database in memory, which lives as long as its connection, and what an application does to
// it.
internal static class TestDatabase
{
    // Each table, with 1 for a STRICT one.
    internal const string StrictTables = """
        SELECT name || ' ' || strict FROM pragma_table_list
        WHERE schema = 'main' AND name NOT LIKE 'sqlite\_%' ESCAPE '\' ORDER BY name
        """;

    internal static SqliteConnection Create(Action<ModelBuilder> configure)
    {
        using var context = ApplicationContext.Create(configure, UseStrictTables);
        return Create(context.Database.GenerateCreateScript());
    }

    internal static SqliteConnection Create(string sql)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        connection.Execute(sql);
        return connection;
    }

    internal static void Execute(this SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // The first column of each row.
    internal static string[] Read(this SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(reader.GetString(0));

        return [.. values];
    }

    // The migration that `dotnet ef migrations add` writes between two models, run as Migrate runs
    // it. Returns its SQL.
    internal static string Upgrade(
        this SqliteConnection connection,
        Action<ModelBuilder> older,
        Action<ModelBuilder> newer
    )
    {
        using var before = ApplicationContext.Create(older, UseStrictTables);
        using var after = ApplicationContext.Create(newer, UseStrictTables, connection);
        return after.Run(
            after
                .GetService<IMigrationsModelDiffer>()
                .GetDifferences(
                    before.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
                    after.GetService<IDesignTimeModel>().Model.GetRelationalModel()
                )
        );
    }

    internal static string Run(this DbContext context, IReadOnlyList<MigrationOperation> operations)
    {
        var commands = context
            .GetService<IMigrationsSqlGenerator>()
            .Generate(operations, context.GetService<IDesignTimeModel>().Model);
        context
            .GetService<IMigrationCommandExecutor>()
            .ExecuteNonQuery(commands, context.GetService<IRelationalConnection>());
        return string.Concat(commands.Select(command => command.CommandText));
    }

    internal static void UseStrictTables(DbContextOptionsBuilder options) =>
        options.UseSqliteStrictTables();
}
