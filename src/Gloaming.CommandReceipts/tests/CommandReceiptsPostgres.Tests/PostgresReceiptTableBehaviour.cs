using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Postgres.Tests;

public sealed class PostgresReceiptTableBehaviour(PostgreSqlFixture postgres)
    : ReceiptTableBehaviour(new PostgresHarness(postgres));
