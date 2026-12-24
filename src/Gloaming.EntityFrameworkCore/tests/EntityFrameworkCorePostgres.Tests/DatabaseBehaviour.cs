using Gloaming.EntityFrameworkCore.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.EntityFrameworkCore.Postgres.Tests;

public sealed class PostgresDatabaseBehaviourTests(PostgreSqlFixture postgres)
    : DatabaseBehaviourTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresCallerTransactionTests(PostgreSqlFixture postgres)
    : CallerTransactionTests(new PostgreSqlDatabase(postgres));
