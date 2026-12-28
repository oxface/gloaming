using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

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

    // The verification reads only the catalog, so it waits for a catalog's own table.
    protected override string HoldVerificationSql =>
        "LOCK TABLE pg_catalog.pg_attrdef IN ACCESS EXCLUSIVE MODE";

    // The statements before the verification reads its first table: the question for the TEMPORARY
    // privilege looks a function up, and the temporary table is written to pg_class.
    [Theory]
    [InlineData("pg_catalog.pg_proc", "ACCESS EXCLUSIVE")]
    [InlineData("pg_catalog.pg_class", "SHARE")]
    public async Task Verify_CancelledWhileAnEarlierStatementWaits_ThrowsTheCallersCancellation(
        string catalog,
        string mode
    )
    {
        // A new backend, which has looked nothing up yet.
        await using (var first = (NpgsqlConnection)await _harness.OpenAsync(Token))
            NpgsqlConnection.ClearPool(first);

        await using var connection = await _harness.OpenAsync(Token);
        await using var holder = new NpgsqlConnection(_harness.ConnectionString);
        await holder.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (
            var hold = new NpgsqlCommand($"LOCK TABLE {catalog} IN {mode} MODE", holder, holding)
        )
            await hold.ExecuteNonQueryAsync(Token);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = _harness.VerifyTableAsync(connection, caller.Token);
        await PostgreSqlSessions.WaitForWaiterAsync(holding, catalog, waiting, Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }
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
