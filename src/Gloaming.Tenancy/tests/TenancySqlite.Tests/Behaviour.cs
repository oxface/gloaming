using Gloaming.Tenancy.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.Sqlite.Tests;

public sealed class SqliteGuidOwnershipTests(SqliteFixture sqlite)
    : GuidOwnershipBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteJsonOwnershipTests(SqliteFixture sqlite)
    : JsonOwnershipBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRelationalOwnershipTests(SqliteFixture sqlite)
    : RelationalOwnershipBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteTextOwnerCollationTests(SqliteFixture sqlite)
    : TextOwnerCollationBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteOwnershipTests(SqliteFixture sqlite)
    : OwnershipBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteStringOwnershipTests(SqliteFixture sqlite)
    : StringOwnershipBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteRelationalMappingTests(SqliteFixture sqlite)
    : RelationalMappingBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteUnsupportedMappingTests(SqliteFixture sqlite)
    : UnsupportedMappingBehaviour(new SqliteDatabase(sqlite));

public sealed class SqliteMappingBoundaryTests(SqliteFixture sqlite)
    : MappingBoundaryBehaviour(new SqliteDatabase(sqlite));
