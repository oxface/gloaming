using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.EventSourcing.Sqlite.Tests;

// A single writer cannot run the competitor that holds the rebuild's row lock, so the rebuild
// cancellation proof is not derived here; see RebuildCancellationTests.
public sealed class SqliteAppendTests(SqliteFixture sqlite)
    : AppendTests(new SqliteDatabase(sqlite));

public sealed class SqliteConcurrencyTests(SqliteFixture sqlite)
    : ConcurrencyTests(new SqliteDatabase(sqlite));

public sealed class SqliteEventHistoryReaderTests(SqliteFixture sqlite)
    : EventHistoryReaderTests(new SqliteDatabase(sqlite));

public sealed class SqliteChangeDetectionTests(SqliteFixture sqlite)
    : ChangeDetectionTests(new SqliteDatabase(sqlite));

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
