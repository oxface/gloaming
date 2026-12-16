using Gloaming.Persistence.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Persistence.EntityFrameworkCore.Tests;

// The model-only proofs with Npgsql's model conventions. They build models and stop every save
// before EF opens a connection, so this suite starts no PostgreSQL container: the harness is
// used only for its EF provider and SQL syntax, never to create a database.
internal static class ModelOnlyPostgreSql
{
    internal static readonly TestDatabase Database = new PostgreSqlDatabase(postgres: null!);
}

public sealed class PostgresOwnershipTests() : OwnershipTests(ModelOnlyPostgreSql.Database);

public sealed class PostgresStringOwnershipTests()
    : StringOwnershipTests(ModelOnlyPostgreSql.Database);

public sealed class PostgresRelationalMappingTests()
    : RelationalMappingTests(ModelOnlyPostgreSql.Database);

public sealed class PostgresUnsupportedMappingTests()
    : UnsupportedMappingTests(ModelOnlyPostgreSql.Database);

public sealed class PostgresMappingBoundaryTests()
    : MappingBoundaryTests(ModelOnlyPostgreSql.Database);
