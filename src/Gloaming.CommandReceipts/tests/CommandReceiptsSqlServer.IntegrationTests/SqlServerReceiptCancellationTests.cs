using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

public sealed class SqlServerReceiptCancellationTests : ServerReceiptCancellationBehaviour
{
    private readonly SqlServerHarness _harness;

    public SqlServerReceiptCancellationTests(SqlServerFixture sqlServer)
        : this(new SqlServerHarness(sqlServer, readCommittedSnapshot: false)) { }

    private SqlServerReceiptCancellationTests(SqlServerHarness harness)
        : base(harness) => _harness = harness;

    protected override Task WaitForBlockedSessionAsync(CancellationToken cancellationToken) =>
        SqlServerSessions.WaitForBlockedAsync(
            _harness.ConnectionString,
            cancellationToken: cancellationToken
        );

    protected override string LockTableSql =>
        $"ALTER TABLE {_harness.ReceiptTable} SET (LOCK_ESCALATION = TABLE)";

    // The verification reads the live table with locks, so it waits for a migration that is not
    // committed.
    protected override string HoldVerificationSql =>
        $"ALTER TABLE {_harness.ReceiptTable} ADD region int NULL";
}
