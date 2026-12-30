using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Sqlite.Tests;

public sealed class SqliteHistoryTests(SqliteFixture sqlite)
    : HistoryBehaviour(new SqliteDatabase(sqlite))
{
    // The store checks the key that a serialized session brings before it reads or writes, so one
    // database proves it.
    [Fact]
    public async Task RestoredSessionKey_OutsideTheRule_IsRejectedOnLoadAndStore()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        JsonElement serialized;
        string sessionKey;
        await using (var database = Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.CreateSessionAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("first", session, cancellationToken: Token);
            serialized = await agent.SerializeSessionAsync(session, cancellationToken: Token);
            sessionKey = (
                await database.Set<AgentHistorySnapshot>().AsNoTracking().SingleAsync(Token)
            ).SessionKey;
            await transaction.CommitAsync(Token);
        }

        foreach (string invalid in new[] { " ", new string('s', 201), "session " })
        {
            using var document = JsonDocument.Parse(
                serialized.GetRawText().Replace(sessionKey, invalid, StringComparison.Ordinal)
            );
            await using var database = Open(connection);
            var history = new EfChatHistoryProvider<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                "editor"
            );
            var agent = new ChatClientAgent(
                client,
                new ChatClientAgentOptions { ChatHistoryProvider = history }
            );
            var session = await agent.DeserializeSessionAsync(
                document.RootElement,
                cancellationToken: Token
            );
            var load = await Assert.ThrowsAsync<ArgumentException>(() =>
                agent.RunAsync("load", session, cancellationToken: Token)
            );
            Assert.Equal("session", load.ParamName);

            await using var transaction = await database.Database.BeginTransactionAsync(Token);
#pragma warning disable MAAI001 // Native successful-invocation hook reaches the store path directly.
            var store = await Assert.ThrowsAsync<ArgumentException>(async () =>
                await history.InvokedAsync(
                    new(
                        agent,
                        session,
                        [new(ChatRole.User, "request")],
                        [new(ChatRole.Assistant, "response")]
                    ),
                    Token
                )
            );
#pragma warning restore MAAI001
            Assert.Equal("session", store.ParamName);
            Assert.Equal(1, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
        }
    }
}
