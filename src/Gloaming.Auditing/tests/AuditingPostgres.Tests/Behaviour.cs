using Gloaming.Auditing.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Auditing.Postgres.Tests;

public sealed class PostgresGuardTests(PostgreSqlFixture postgres)
    : GuardBehaviour(new PostgreSqlDatabase(postgres));

public sealed class PostgresTransactionTests(PostgreSqlFixture postgres)
    : TransactionBehaviour(new PostgreSqlDatabase(postgres));
