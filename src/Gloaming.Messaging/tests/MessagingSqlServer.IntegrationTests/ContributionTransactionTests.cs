using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The transactions that contribution sets accept, the wait for an open registration, which PostgreSQL
// doesn't have, and a token that is cancelled while a statement other than the shared one waits.
public sealed class ContributionTransactionTests(SqlServerFixture sqlServer)
    : SchedulingSuite<BillingStore>
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(IsolationLevel.ReadUncommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task ContributionOperations_OutsideReadCommitted_AreRejectedExceptRegistering(
        IsolationLevel isolation
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        var key = Set();
        var sets = harness.ContributionSets();
        await using var session = await harness.Server.OpenAsync();
        await using var transaction = await session.BeginTransactionAsync(isolation, Token);

        await sets.RegisterAsync(transaction, key, Definition(), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sets.AddAsync(transaction, key, "ana", Value(), Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sets.TimeoutAsync(transaction, key, Due, Token)
        );
        await transaction.CommitAsync(Token);

        Assert.Equal(1L, await harness.CountAsync(harness.SetTable, "state = 1"));
        Assert.Equal(0L, await harness.CountAsync(harness.ContributionTable));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Contribution_DuringAnOpenRegistration_WaitsAndJoinsTheCommittedSet(
        bool readCommittedSnapshot
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot
        );
        var key = Set();
        await using var registration = await harness.Storage.BeginAsync();
        await harness
            .ContributionSets()
            .RegisterAsync(registration.Transaction, key, Definition(), Token);

        var adding = AddAsync(harness, key, "ana");
        await harness.WaitUntilBlockedAsync(adding);
        await registration.CommitAsync();

        Assert.Equal(ContributionResult.Accepted, await adding.WaitAsync(Bound, Token));
    }

    // Another transaction has registered the same set and not ended. The set has no timeout, whose
    // signal would wait first.
    [Fact]
    public async Task Registering_CancelledWhileItWaits_ReportsTheCallersCancellation()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        var key = Set();
        await using var holder = await harness.Storage.BeginAsync();
        await RegisterAsync(holder.Transaction, Token);

        await AssertCancelledAsync(harness, "INSERT INTO", RegisterAsync);

        Task RegisterAsync(DbTransaction transaction, CancellationToken token) =>
            harness
                .ContributionSets()
                .RegisterAsync(transaction, key, new(["ana"], 1, Message(), null), token);
    }

    // Writers of the consumer's own, which take no lock on the set. With READ_COMMITTED_SNAPSHOT off, a
    // read waits for a contribution that one of them changed, and the count for one that it added.
    [Theory]
    [InlineData("SELECT name", "ana", "UPDATE {1} SET payload = payload")]
    [InlineData(
        "SELECT COUNT(*)",
        "ben",
        "INSERT INTO {1} SELECT scope_key, work_id, generation_id, N'cyd', name, 1, payload FROM {1}"
    )]
    [InlineData("INSERT INTO", "ben", "SELECT name INTO #held FROM {1} WITH (HOLDLOCK)")]
    [InlineData("UPDATE", null, "SELECT state INTO #held FROM {0} WITH (REPEATABLEREAD)")]
    public async Task Operation_CancelledWhileALaterStatementWaits_ReportsTheCallersCancellation(
        string statement,
        string? contributor,
        string hold
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false
        );
        var key = Set();
        await harness.CommitAsync(transaction =>
            harness
                .ContributionSets()
                .RegisterAsync(
                    transaction,
                    key,
                    new(["ana", "ben", "cyd"], 3, Message(), new(Due, Message(), Message())),
                    Token
                )
        );
        await AddAsync(harness, key, "ana");
        await using var holder = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(
            hold.Replace("{0}", harness.SetTable, StringComparison.Ordinal)
                .Replace("{1}", harness.ContributionTable, StringComparison.Ordinal),
            holder
        );

        await AssertCancelledAsync(harness, statement, (transaction, token) =>
            contributor is null
                ? harness.ContributionSets().TimeoutAsync(transaction, key, Due, token)
                : harness.ContributionSets().AddAsync(transaction, key, contributor, Value(), token)
        );
    }

    // The operation waits in the statement that has the text, and nowhere before it.
    private static async Task AssertCancelledAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        string statement,
        Func<DbTransaction, CancellationToken, Task> operation
    )
    {
        await using var transaction = await harness.Storage.BeginAsync();
        int session = ((SqlConnection)transaction.Transaction.Connection!).ServerProcessId;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = operation(transaction.Transaction, caller.Token);
        await harness.WaitUntilBlockedAsync(transaction);
        await using var command = harness.Storage.Reads.CreateCommand();
        command.CommandText = $"""
            SELECT statement.text FROM sys.dm_exec_requests AS request
            CROSS APPLY sys.dm_exec_sql_text(request.sql_handle) AS statement
            WHERE request.session_id = {session}
            """;
        Assert.Contains(
            statement,
            (string)(await command.ExecuteScalarAsync(Token))!,
            StringComparison.Ordinal
        );

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
}
