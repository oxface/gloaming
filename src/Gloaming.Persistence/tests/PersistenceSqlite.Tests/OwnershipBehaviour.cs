using Gloaming.Persistence.TestSupport;
using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Persistence.Sqlite.Tests;

public sealed class SqliteGuidOwnershipTests(SqliteFixture sqlite)
    : GuidOwnershipTests(new SqliteDatabase(sqlite));

public sealed class SqliteJsonOwnershipTests(SqliteFixture sqlite)
    : JsonOwnershipTests(new SqliteDatabase(sqlite));

public sealed class SqliteRelationalOwnershipTests(SqliteFixture sqlite)
    : RelationalOwnershipTests(new SqliteDatabase(sqlite));

public sealed class SqliteTextOwnerCollationTests(SqliteFixture sqlite)
    : TextOwnerCollationTests(new SqliteDatabase(sqlite));

public sealed class SqliteOwnershipTests(SqliteFixture sqlite)
    : OwnershipTests(new SqliteDatabase(sqlite));

public sealed class SqliteStringOwnershipTests(SqliteFixture sqlite)
    : StringOwnershipTests(new SqliteDatabase(sqlite));

public sealed class SqliteRelationalMappingTests(SqliteFixture sqlite)
    : RelationalMappingTests(new SqliteDatabase(sqlite));

public sealed class SqliteUnsupportedMappingTests(SqliteFixture sqlite)
    : UnsupportedMappingTests(new SqliteDatabase(sqlite));

public sealed class SqliteMappingBoundaryTests(SqliteFixture sqlite)
    : MappingBoundaryTests(new SqliteDatabase(sqlite));
