using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Postgres.Tests;

public sealed class PostgresReceiptCancellationTests : ReceiptCancellationBehaviour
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
