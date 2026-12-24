using Gloaming.EventReactions.TestSupport;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.EventReactions.Sqlite.Tests;

public sealed class SqliteSaveTests(SqliteFixture sqlite) : SaveTests(new SqliteDatabase(sqlite));

public sealed class SqliteEventOrderingTests(SqliteFixture sqlite)
    : EventOrderingTests(new SqliteDatabase(sqlite));

public sealed class SqliteAdHocSourceTests(SqliteFixture sqlite)
    : AdHocSourceTests(new SqliteDatabase(sqlite));

public sealed class SqliteRegistrationTests(SqliteFixture sqlite)
    : RegistrationTests(new SqliteDatabase(sqlite));

public sealed class SqliteEndedTransactionTests(SqliteFixture sqlite)
    : EndedTransactionTests(new SqliteDatabase(sqlite));
