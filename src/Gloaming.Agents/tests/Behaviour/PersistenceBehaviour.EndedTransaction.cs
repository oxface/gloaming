using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// The caller's transaction was committed underneath EF, which keeps it as the context's current
// one.
public abstract partial class PersistenceBehaviour
{
    [Theory]
    [InlineData("history")]
    [InlineData("checkpoint")]
    [InlineData("entry")]
    public async Task StoreCall_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyCommand(
        string record
    )
    {
        var commands = new CommandCount();
        await using var database = new DemoContext(Options(await DatabaseAsync(), commands));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // The first call gives the history a snapshot, which the second one reads.
        var store = await StoreCallAsync(database, record);
        await store();
        await transaction.GetDbTransaction().CommitAsync(Token);
        commands.Started = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(store);

        Assert.Equal(0, commands.Started);
    }

    // One store's call, which can be repeated in one agent session.
    private static async Task<Func<Task>> StoreCallAsync(DemoContext database, string record)
    {
        var payload = JsonSerializer.SerializeToElement("value");
        if (record == "checkpoint")
        {
            var checkpoints = new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            );
            return () => checkpoints.CreateCheckpointAsync("session", payload).AsTask();
        }

        if (record == "entry")
        {
            var transcript = new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document"
            );
            return () =>
                transcript.AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    payload,
                    DateTimeOffset.UtcNow,
                    Token
                );
        }

        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        var history = new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            "editor"
        );
#pragma warning disable MAAI001 // Native successful-invocation hook stores one snapshot directly.
        return () =>
            history
                .InvokedAsync(
                    new(
                        agent,
                        session,
                        [new(ChatRole.User, "request")],
                        [new(ChatRole.Assistant, "response")]
                    ),
                    Token
                )
                .AsTask();
#pragma warning restore MAAI001
    }

    // Counts the commands EF is about to send for the caller's context and the stores' own.
    private sealed class CommandCount : DbCommandInterceptor
    {
        public int Started { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }
}
