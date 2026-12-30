using System.Text.Json;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A stored workflow that .NET can no longer read.
public abstract class WorkflowUnreadableRowBehaviour(WorkflowHarness harness)
    : WorkflowSuite(harness)
{
    private const string StoredFragment = "stored-fragment";

    private const string UnreadableOperation =
        $$"""{"Protocol":1,"Operations":["{{StoredFragment}}"]}""";

    // Each parses as a ledger, so the reader has no error of its own to report.
    private const string NullOperation = """{"Protocol":1,"Operations":[null]}""";
    private const string UnknownProtocol = """{"Protocol":2,"Operations":[]}""";

    // Every database stores this document, and the reader stops at 64 levels.
    private static readonly string TooDeep = new string('[', 65) + new string(']', 65);

    public static TheoryData<string, string, string> UnreadableColumns =>
        new()
        {
            { "read", "state", "null" },
            { "read", "state", $"[\"{StoredFragment}\"]" },
            { "read", "state", TooDeep },
            { "start", "state", $"[\"{StoredFragment}\"]" },
            { "start", "initial_input", TooDeep },
            { "reply", "state", $"[\"{StoredFragment}\"]" },
            { "reply", "operations", UnreadableOperation },
            { "reply", "operations", NullOperation },
            { "reply", "operations", UnknownProtocol },
            { "signal", "state", $"[\"{StoredFragment}\"]" },
            { "signal", "operations", UnreadableOperation },
            { "signal", "operations", NullOperation },
            { "signal", "operations", UnknownProtocol },
        };

    [Theory]
    [MemberData(nameof(UnreadableColumns))]
    public async Task StoredWorkflow_WithAnUnreadableColumn_IsRejectedAsCorruptNamingTheWorkflow(
        string call,
        string column,
        string value
    )
    {
        var failure = await UnreadableAsync(call, column, $"'{value}'");

        // These values parse, so only then is there no reader error to keep.
        if (value is "null" or NullOperation or UnknownProtocol)
            Assert.Null(failure);
        else
            Assert.IsAssignableFrom<JsonException>(failure);
    }

    // Stores the SQL value in the column, makes the call and returns the reader's own error.
    protected async Task<Exception?> UnreadableAsync(string call, string column, string valueSql)
    {
        var connection = await Database();
        var methods = new WorkspaceMethods { PauseAtStart = call == "signal" };
        var started = await Start(connection, methods, new(Guid.NewGuid(), "tenant-alpha"));
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await using (var corrupt = db.Database.GetDbConnection().CreateCommand())
        {
            corrupt.Transaction = tx.GetDbTransaction();
            corrupt.CommandText =
                $"UPDATE {Provider.Table(Processes.Schema, Processes.Name)} SET {column} = {valueSql}";
            Assert.Equal(1, await corrupt.ExecuteNonQueryAsync(Token));
        }

        var runner = Runner(methods);
        var transaction = tx.GetDbTransaction();
        Task CallAsync() =>
            call switch
            {
                "read" => (Task)runner.ReadAsync(transaction, started.Key, Token),
                "start" => runner.StartAsync(transaction, started.Key, new("workspace"), Token),
                "reply" => runner.HandleReplyAsync(
                    transaction,
                    started.Key,
                    Reply(started, true),
                    Token
                ),
                _ => runner.SignalAsync(transaction, started.Key, new RetryRelease(), Token),
            };

        var refused = await Assert.ThrowsAsync<InvalidDataException>(CallAsync);

        Assert.Contains("workspace", refused.Message, StringComparison.Ordinal);
        Assert.Contains(started.Key.Id.ToString("D"), refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(StoredFragment, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant-alpha", refused.Message, StringComparison.Ordinal);
        return refused.InnerException;
    }

    // The state type's own refusal is the consumer's exception, not the text reader's.
    [Fact]
    public async Task StoredState_ItsOwnConstructorRefuses_KeepsTheConstructorsException()
    {
        var connection = await Database();
        var definition = new WorkflowBuilder<SetupWorkspace, CheckedState>(
            "checked-state",
            1,
            WorkspaceMethods.Json
        )
            .StartWith(
                new StartHandler<SetupWorkspace, CheckedState>(
                    (_, _) => WorkflowTurn.Complete(new CheckedState(1))
                )
            )
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        await using var db = Context(connection);
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        var transaction = tx.GetDbTransaction();
        await Runner(definition).StartAsync(transaction, key, new("workspace"), Token);
        await using (var change = db.Database.GetDbConnection().CreateCommand())
        {
            change.Transaction = transaction;
            change.CommandText =
                $"UPDATE {Provider.Table(Processes.Schema, Processes.Name)} SET state = '{{\"count\":-1}}'";
            Assert.Equal(1, await change.ExecuteNonQueryAsync(Token));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Runner(definition).ReadAsync(transaction, key, Token)
        );
    }

    private sealed class CheckedState
    {
        public CheckedState(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);

            Count = count;
        }

        public int Count { get; }
    }
}
