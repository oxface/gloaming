using Gloaming.Persistence.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.Persistence.SqlServer.IntegrationTests;

public sealed class SqlServerGuidOwnershipTests(SqlServerFixture sqlServer)
    : GuidOwnershipTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerJsonOwnershipTests(SqlServerFixture sqlServer)
    : JsonOwnershipTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRelationalOwnershipTests(SqlServerFixture sqlServer)
    : RelationalOwnershipTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerTextOwnerCollationTests(SqlServerFixture sqlServer)
    : TextOwnerCollationTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerOwnershipTests(SqlServerFixture sqlServer)
    : OwnershipTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerStringOwnershipTests(SqlServerFixture sqlServer)
    : StringOwnershipTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRelationalMappingTests(SqlServerFixture sqlServer)
    : RelationalMappingTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerUnsupportedMappingTests(SqlServerFixture sqlServer)
    : UnsupportedMappingTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerMappingBoundaryTests(SqlServerFixture sqlServer)
    : MappingBoundaryTests(new SqlServerDatabase(sqlServer));
