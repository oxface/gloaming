using Gloaming.EventSourcing.TestSupport;
using Gloaming.EventSourcing.TestSupport.Storage;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.EventSourcing.Sqlite.Tests;

// SQLite admits one writer, so the classes whose proofs need a second one beside the first are not
// derived here: CompetingWriterTests, VersionedReadRepairTests, RegenerationContentionTests and
// RebuildCancellationTests. SqliteSingleWriterTests proves what happens instead.
public sealed class SqliteAppendTests(SqliteFixture sqlite)
    : AppendTests(new SqliteDatabase(sqlite));

public sealed class SqliteStoreTests(SqliteFixture sqlite) : StoreTests(new SqliteDatabase(sqlite));

public sealed class SqliteMixedSaveTests(SqliteFixture sqlite)
    : MixedSaveTests(new SqliteDatabase(sqlite));

public sealed class SqliteMixedSaveUniqueViolationTests(SqliteFixture sqlite)
    : MixedSaveUniqueViolationTests(new SqliteDatabase(sqlite));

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

public sealed class SqliteRegenerationConnectionTests(SqliteFixture sqlite)
    : RegenerationConnectionTests(new SqliteDatabase(sqlite));

public sealed class SqliteEndedTransactionReadTests(SqliteFixture sqlite)
    : EndedTransactionReadTests(new SqliteDatabase(sqlite));
