using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Auditing.Sqlite.Tests;

public sealed class SqliteGuardTests(SqliteFixture sqlite) : GuardTests(new SqliteDatabase(sqlite));

public sealed class SqliteTransactionTests(SqliteFixture sqlite)
    : TransactionTests(new SqliteDatabase(sqlite));
