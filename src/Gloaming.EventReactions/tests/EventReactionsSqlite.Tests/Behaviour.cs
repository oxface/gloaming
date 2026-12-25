using Gloaming.EventReactions.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventReactions.Sqlite.Tests;

public sealed class SqliteSaveTests(SqliteFixture sqlite)
    : SaveBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteEventOrderingTests(SqliteFixture sqlite)
    : EventOrderingBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteAdHocSourceTests(SqliteFixture sqlite)
    : AdHocSourceBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRegistrationTests(SqliteFixture sqlite)
    : RegistrationBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteEndedTransactionTests(SqliteFixture sqlite)
    : EndedTransactionBehaviour(new SqliteDatabase(sqlite));
