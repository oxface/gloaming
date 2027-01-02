using System.Data;
using System.Data.Common;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What a batch of workflow retention does beside other open transactions, and the isolation it
// requires. SQLite has one writer at a time, so PostgreSQL's and SQL Server's suites derive this
// class. A lock wait fails by itself, so that a slow run is not taken for a blocked one.
public abstract class ServerWorkflowRetentionBehaviour(WorkflowHarness harness)
    : WorkflowSuite(harness)
{
    protected static readonly DateTimeOffset Cutoff = new(2001, 1, 10, 0, 0, 0, TimeSpan.Zero);

    // The repeated start answers from the oldest workflow, which its turn keeps locked.
    [Fact]
    public async Task WorkflowRetention_BesideAnOpenRepeatedStart_PassesItsWorkflowWithoutWaiting()
    {
        var connection = await Database();
        var keys = await CompleteSeveral(connection, 3);
        await using var starting = await Session.BeginAsync(this, connection);
        await Runner(new WorkspaceMethods())
            .StartAsync(starting.Transaction, keys[0], new("workspace"), Token);

        await using var retention = await Session.BeginAsync(this, connection);
        Assert.Equal(1, await Delete(retention.Transaction, 1));
        Assert.Equal(1, await Delete(retention.Transaction, 10));
        await retention.Transaction.CommitAsync(Token);
        await starting.Transaction.CommitAsync(Token);

        Assert.Equal([true, false, false], await AreStored(connection, keys));
    }

    [Fact]
    public async Task WorkflowRetention_BesideAnotherCleanerOfTheType_DeletesTheOldestThatAreFree()
    {
        var connection = await Database();
        var keys = await CompleteSeveral(connection, 5);
        await using var first = await Session.BeginAsync(this, connection);
        await using var second = await Session.BeginAsync(this, connection);

        Assert.Equal(2, await Delete(first.Transaction, 2));
        Assert.Equal(2, await Delete(second.Transaction, 2));
        Assert.Equal(1, await Delete(first.Transaction, 10));
        await first.Transaction.RollbackAsync(Token);
        await second.Transaction.CommitAsync(Token);

        Assert.Equal([true, true, false, false, true], await AreStored(connection, keys));
    }

    // The start of a new workflow and the turn of a waiting one hold rows that the batch doesn't
    // want, and want none that it holds.
    [Fact]
    public async Task Turns_OfOtherWorkflowsBesideAnOpenRetentionBatch_NeitherWaitNorMakeItWait()
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var waiting = await Start(connection, methods, Key(900));
        await CompleteSeveral(connection, 2);
        await using var turns = await Session.BeginAsync(this, connection);
        await using var retention = await Session.BeginAsync(this, connection);

        await Runner(methods).StartAsync(turns.Transaction, Key(950), new("workspace"), Token);
        Assert.Equal(2, await Delete(retention.Transaction, 10));
        await Runner(methods)
            .HandleReplyAsync(turns.Transaction, waiting.Key, Reply(waiting, true), Token);
        await turns.Transaction.CommitAsync(Token);
        await retention.Transaction.CommitAsync(Token);

        await using var observer = Context(connection);
        Assert.Equal(2, await Stored(observer, "status = 1"));
        Assert.Equal(2, await Stored(observer));
    }

    // The start waits for the batch and then finds what it left.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_OfAWorkflowThatAnOpenBatchDeletes_WaitsAndRunsAgainOnlyIfThatCommits(
        bool batchCommits
    )
    {
        var connection = await Database();
        var key = (await CompleteSeveral(connection, 1))[0];
        var methods = new WorkspaceMethods();
        await using var retention = await Session.BeginAsync(this, connection);
        Assert.Equal(1, await Delete(retention.Transaction, 10));

        var starting = Task.Run(() => Start(connection, methods, key), Token);
        await Harness.WaitUntilBlocked(connection, starting);
        if (batchCommits)
            await retention.Transaction.CommitAsync(Token);
        else
            await retention.Transaction.RollbackAsync(Token);

        var answer = await starting.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(batchCommits ? 1 : 2, answer.Version);
        Assert.Equal(batchCommits ? 1 : 0, methods.Invocations.Count);
    }

    [Theory]
    [InlineData(IsolationLevel.ReadUncommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task WorkflowRetention_InAnotherIsolationThanReadCommitted_IsRejected(
        IsolationLevel isolation
    )
    {
        var connection = await Database();
        var keys = await CompleteSeveral(connection, 1);
        await using (var plain = Provider.Connect(connection))
        {
            await plain.OpenAsync(Token);
            await using var transaction = await plain.BeginTransactionAsync(isolation, Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Delete(transaction, 1));
            await transaction.CommitAsync(Token);
        }

        Assert.Equal([true], await AreStored(connection, keys));
    }

    protected Task<int> Delete(DbTransaction transaction, int batchSize) =>
        Retention().DeleteCompletedBatchAsync(transaction, "workspace", Cutoff, batchSize, Token);

    // Each completed a minute after the one before it. Their IDs count down, so that the order of
    // the key is not the order of the times.
    protected async Task<WorkflowKey[]> CompleteSeveral(string connection, int count)
    {
        WorkflowKey[] keys = [.. Enumerable.Range(1, count).Select(number => Key(100 - number))];
        for (int index = 0; index < count; index++)
            await Complete(connection, keys[index], Cutoff.AddMinutes(index - count));

        return keys;
    }

    // Both databases order these IDs as their numbers.
    private static WorkflowKey Key(int number) =>
        new(new Guid($"00000000-0000-0000-0000-{number:D12}"));

    // One open ReadCommitted transaction whose lock waits are bounded.
    protected sealed class Session : IAsyncDisposable
    {
        private readonly DbConnection _connection;

        private Session(DbConnection connection, DbTransaction transaction)
        {
            _connection = connection;
            Transaction = transaction;
        }

        public DbTransaction Transaction { get; }

        public static async Task<Session> BeginAsync(
            ServerWorkflowRetentionBehaviour suite,
            string connection
        )
        {
            var opened = suite.Provider.Connect(connection);
            await opened.OpenAsync(Token);
            var transaction = await opened.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                Token
            );
            var session = new Session(opened, transaction);
            await session.ExecuteAsync(suite.Provider.LockWaitSql(5000));
            return session;
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var command = _connection.CreateCommand();
            command.Transaction = Transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }

        public async Task<int> CountAsync(string sql)
        {
            await using var command = _connection.CreateCommand();
            command.Transaction = Transaction;
            command.CommandText = sql;
            return (int)(await command.ExecuteScalarAsync(Token))!;
        }

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
