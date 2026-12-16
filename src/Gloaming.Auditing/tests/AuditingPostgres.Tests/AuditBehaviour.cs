using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Auditing.Postgres.Tests;

public sealed class PostgresGuardTests(PostgreSqlFixture postgres)
    : GuardTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresTransactionTests(PostgreSqlFixture postgres)
    : TransactionTests(new PostgreSqlDatabase(postgres));
