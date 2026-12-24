using Gloaming.EntityFrameworkCore.TestSupport;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.EntityFrameworkCore.Sqlite.Tests;

public sealed class SqliteDatabaseBehaviourTests(SqliteFixture sqlite)
    : DatabaseBehaviourTests(new SqliteDatabase(sqlite));

public sealed class SqliteCallerTransactionTests(SqliteFixture sqlite)
    : CallerTransactionTests(new SqliteDatabase(sqlite));
