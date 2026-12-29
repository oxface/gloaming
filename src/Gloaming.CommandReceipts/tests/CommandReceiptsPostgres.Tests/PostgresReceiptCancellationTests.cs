using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres.Tests;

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
