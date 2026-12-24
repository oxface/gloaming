using Microsoft.Data.Sqlite;

namespace Gloaming.Tests.Infrastructure;

// SQLite needs no server: each proof gets its own database file in a directory the suite removes.
public sealed class SqliteFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "gloaming-sqlite-" + Guid.NewGuid().ToString("N")
    );

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
        return ValueTask.CompletedTask;
    }

    public string CreateDatabase() =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".db"),
            Pooling = false,
            DefaultTimeout = 10,
        }.ConnectionString;
}
