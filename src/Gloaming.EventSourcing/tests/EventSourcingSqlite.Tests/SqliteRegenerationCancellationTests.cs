using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.Sqlite.Tests;

public sealed class SqliteRegenerationCancellationTests(SqliteFixture sqlite)
    : RegenerationCancellationTests(new SqliteDatabase(sqlite));
