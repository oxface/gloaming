using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.MappingBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// One database in memory, which lives as long as its connection, and what an application does to
// it.
internal static class MemoryDatabase
{
    internal static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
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

    // The migration that `dotnet ef migrations add` writes between two models, or between none and
    // one, run as Migrate runs it.
    internal static void Upgrade(
        this SqliteConnection connection,
        Action<ModelBuilder>? older,
        Action<ModelBuilder> newer
    )
    {
        using var before = older is null ? null : Context(connection, older);
        using var after = Context(connection, newer);
        var target = after.GetService<IDesignTimeModel>().Model;
        var operations = after
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(
                before?.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
                target.GetRelationalModel()
            );
        after
            .GetService<IMigrationCommandExecutor>()
            .ExecuteNonQuery(
                after.GetService<IMigrationsSqlGenerator>().Generate(operations, target),
                after.GetService<IRelationalConnection>()
            );
    }

    private static MappingContext Context(
        SqliteConnection connection,
        Action<ModelBuilder> configure
    ) =>
        MappingContext.Create(
            options => options.UseSqlite(connection).UseSqliteStrictTables(),
            configure
        );
}
