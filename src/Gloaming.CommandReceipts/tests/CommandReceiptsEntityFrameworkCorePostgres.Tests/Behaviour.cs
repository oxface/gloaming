using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.EntityFrameworkCorePostgres.Tests;

public sealed class PostgresMappedTableTests(PostgreSqlFixture postgres)
    : MappedTableBehaviour(new PostgresHarness(postgres));
