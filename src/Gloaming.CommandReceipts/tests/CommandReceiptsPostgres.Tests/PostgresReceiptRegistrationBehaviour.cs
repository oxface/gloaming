using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Postgres.Tests;

public sealed class PostgresReceiptRegistrationBehaviour(PostgreSqlFixture postgres)
    : ReceiptRegistrationBehaviour(new PostgresHarness(postgres));
