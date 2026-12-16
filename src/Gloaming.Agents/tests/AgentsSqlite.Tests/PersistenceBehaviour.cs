using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Agents.Sqlite.Tests;

public sealed class SqlitePersistenceTests(SqliteFixture sqlite)
    : PersistenceTests(new SqliteDatabase(sqlite));
