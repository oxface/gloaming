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

public sealed class PostgresReceiptDriverCallTests()
    : CancelledDriverCallBehaviour(PostgresHarness.Store, new CancelledNpgsql());

public sealed class PostgresReceiptLockCallTests()
    : CancelledLockCallBehaviour(
        PostgresHarness.Store,
        new CancelledNpgsql(),
        lockCall: DriverCall.NonQuery
    );

// An acquisition's advisory lock and read, a retention's insert, and a verification's question for the
// privilege, its temporary table and the description of each table. Npgsql sends BEGIN with the first
// statement.
public sealed class PostgresReceiptStatementTests : CancelledStatementBehaviour
{
    private readonly PostgresHarness _harness;

    public PostgresReceiptStatementTests(PostgreSqlFixture postgres)
        : this(new PostgresHarness(postgres)) { }

    private PostgresReceiptStatementTests(PostgresHarness harness)
        : base(
            harness,
            new Dictionary<string, int>
            {
                ["acquire"] = 2,
                ["retain"] = 1,
                ["verify"] = 4,
            },
            begins: 0
        ) => _harness = harness;

    protected override async Task<FailingSession> OpenFailingAsync() =>
        await FailingNpgsqlSession.OpenAsync(_harness.ConnectionString, Token);
}
