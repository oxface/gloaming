using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Postgres.Tests;

public sealed class PostgresReceiptBehaviour(PostgreSqlFixture postgres)
    : ReceiptBehaviour(new PostgresHarness(postgres));

public sealed class PostgresReceiptContentionBehaviour(PostgreSqlFixture postgres)
    : ReceiptContentionBehaviour(new PostgresHarness(postgres));

public sealed class PostgresReceiptIsolationBehaviour(PostgreSqlFixture postgres)
    : ReceiptIsolationBehaviour(new PostgresHarness(postgres));

public sealed class PostgresReceiptRegistrationBehaviour(PostgreSqlFixture postgres)
    : ReceiptRegistrationBehaviour(new PostgresHarness(postgres));

public sealed class PostgresReceiptTableBehaviour(PostgreSqlFixture postgres)
    : ReceiptTableBehaviour(new PostgresHarness(postgres));

public sealed class PostgresMappedTableTests(PostgreSqlFixture postgres)
    : MappedTableBehaviour(new PostgresMappedTableHarness(postgres));

public sealed class PostgresReceiptCancellationTests : ServerReceiptCancellationBehaviour
{
    private readonly PostgresHarness _harness;

    public PostgresReceiptCancellationTests(PostgreSqlFixture postgres)
        : this(new PostgresHarness(postgres)) { }

    private PostgresReceiptCancellationTests(PostgresHarness harness)
        : base(harness) => _harness = harness;

    protected override Task WaitForBlockedSessionAsync(CancellationToken cancellationToken) =>
        PostgreSqlSessions.WaitForBlockedAsync(
            _harness.ConnectionString,
            cancellationToken: cancellationToken
        );

    protected override string LockTableSql =>
        $"LOCK TABLE {_harness.ReceiptTable} IN ACCESS EXCLUSIVE MODE";
}
