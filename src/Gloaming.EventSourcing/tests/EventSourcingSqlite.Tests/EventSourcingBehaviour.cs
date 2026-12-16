using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.EventSourcing.Sqlite.Tests;

// SQLite has no server-side sleep to hold an executing replacement, so the rebuild cancellation
// proof is not derived here; see RebuildCancellationTests.
public sealed class SqliteAppendTests(SqliteFixture sqlite)
    : AppendTests(new SqliteDatabase(sqlite));

public sealed class SqliteConcurrencyTests(SqliteFixture sqlite)
    : ConcurrencyTests(new SqliteDatabase(sqlite));

public sealed class SqliteEventHistoryReaderTests(SqliteFixture sqlite)
    : EventHistoryReaderTests(new SqliteDatabase(sqlite));

public sealed class SqliteGuardTests(SqliteFixture sqlite) : GuardTests(new SqliteDatabase(sqlite));

public sealed class SqliteKeyConfigurationTests(SqliteFixture sqlite)
    : KeyConfigurationTests(new SqliteDatabase(sqlite));

public sealed class SqliteKeyQueryTests(SqliteFixture sqlite)
    : KeyQueryTests(new SqliteDatabase(sqlite));

public sealed class SqliteRebuildSaveTests(SqliteFixture sqlite)
    : RebuildSaveTests(new SqliteDatabase(sqlite));

public sealed class SqliteRebuildTests(SqliteFixture sqlite)
    : RebuildTests(new SqliteDatabase(sqlite));

public sealed class SqliteRegenerationTests(SqliteFixture sqlite)
    : RegenerationTests(new SqliteDatabase(sqlite));

public sealed class SqliteRegistrationTests(SqliteFixture sqlite)
    : RegistrationTests(new SqliteDatabase(sqlite));

public sealed class SqliteSaveAdmissionTests(SqliteFixture sqlite)
    : SaveAdmissionTests(new SqliteDatabase(sqlite));
