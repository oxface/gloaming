using Gloaming.EntityFrameworkCore.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EntityFrameworkCore.Sqlite.Tests;

public sealed class SqliteDatabaseBehaviourTests(SqliteFixture sqlite)
    : DatabaseBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteCallerTransactionTests(SqliteFixture sqlite)
    : CallerTransactionBehaviour(new SqliteDatabase(sqlite));
