using Gloaming.Tenancy.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Tenancy.EntityFrameworkCore.Tests;

// The model-only proofs with Npgsql's model conventions. They build models and stop every save
// before EF opens a connection, so this suite starts no PostgreSQL container.
public sealed class PostgresOwnershipTests() : OwnershipTests(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresStringOwnershipTests()
    : StringOwnershipTests(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresRelationalMappingTests()
    : RelationalMappingTests(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresUnsupportedMappingTests()
    : UnsupportedMappingTests(PostgreSqlDatabase.ModelOnly);

public sealed class PostgresMappingBoundaryTests()
    : MappingBoundaryTests(PostgreSqlDatabase.ModelOnly);
