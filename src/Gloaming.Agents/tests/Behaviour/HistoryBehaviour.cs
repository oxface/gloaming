using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// What an agent reads of its stored history: its own context, by its own session key, with the tool
// messages, and after a reducer.
public abstract class HistoryBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task RestoredSession_FromBeforeALaterTurn_ReadsNoLaterOrForeignContext()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        JsonElement earlier;
        string sessionKey;
        await using (var database = Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.CreateSessionAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("original-marker", session, cancellationToken: Token);
            earlier = await agent.SerializeSessionAsync(session, cancellationToken: Token);
            Assert.DoesNotContain(
                "original-marker",
                earlier.GetRawText(),
                StringComparison.Ordinal
            );
            var snapshot = await database
                .Set<AgentHistorySnapshot>()
                .AsNoTracking()
                .SingleAsync(Token);
            sessionKey = snapshot.SessionKey;
            // The session's state is property names and values, with no type name.
            Assert.Equal(
                $$"""{"sessionKey":"{{sessionKey}}","head":"{{snapshot.Id}}"}""",
                earlier.GetProperty("stateBag").GetProperty("gloaming:history:editor").GetRawText()
            );
            await agent.RunAsync("later-marker", session, cancellationToken: Token);
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.DeserializeSessionAsync(earlier, cancellationToken: Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("branch-marker", session, cancellationToken: Token);
            await transaction.CommitAsync(Token);
            Assert.Contains("original-marker", client.Inputs[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("later-marker", client.Inputs[^1], StringComparison.Ordinal);
            Assert.Equal(3, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
        }

        int calls = client.Inputs.Count;
        foreach (var scope in new[] { ("foreign", "document"), ("demo", "foreign") })
        {
            await using var database = Open(connection, scope.Item1);
            var agent = Agent(database, client, scope.Item2);
            var session = await agent.DeserializeSessionAsync(earlier, cancellationToken: Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                agent.RunAsync("denied", session, cancellationToken: Token)
            );
            Assert.Equal(calls, client.Inputs.Count);
        }

        await using (var database = Open(connection))
        {
            var wrongSession = JsonDocument.Parse(
                earlier.GetRawText().Replace(sessionKey, "wrong-session", StringComparison.Ordinal)
            );
            var agent = Agent(database, client);
            var session = await agent.DeserializeSessionAsync(
                wrongSession.RootElement,
                cancellationToken: Token
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                agent.RunAsync("denied", session, cancellationToken: Token)
            );
            Assert.Equal(calls, client.Inputs.Count);
            wrongSession.Dispose();
        }

        await using (var database = Open(connection))
        {
            var agent = Agent(database, client, agentKey: "other-agent");
            var session = await agent.DeserializeSessionAsync(earlier, cancellationToken: Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await agent.RunAsync("new-agent", session, cancellationToken: Token);
            Assert.DoesNotContain("original-marker", client.Inputs[^1], StringComparison.Ordinal);
            await transaction.RollbackAsync(Token);
        }
    }

    [Fact]
    public async Task HistoryAndTranscript_WithToolCallsOrAReducer_KeepToolMessagesAndEntryButDropReducedContext()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        var client = new RecordingClient();
        var provider = new EfChatHistoryProvider<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "tools",
            "editor"
        );
        var agent = new ChatClientAgent(client);
        var session = await agent.CreateSessionAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
#pragma warning disable MAAI001 // Deliberately exercise the native typed-message persistence boundary.
        await provider.InvokedAsync(
            new(
                agent,
                session,
                [new(ChatRole.User, "Find it")],
                [
                    new(
                        ChatRole.Assistant,
                        [
                            new FunctionCallContent(
                                "call-1",
                                "lookup",
                                new Dictionary<string, object?> { ["key"] = "item" }
                            ),
                        ]
                    ),
                    new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]),
                    new(ChatRole.Assistant, "Found it"),
                ]
            ),
            Token
        );
        var messages = (await provider.InvokingAsync(new(agent, session, []), Token)).ToArray();
#pragma warning restore MAAI001
        Assert.Equal(4, messages.Length);
        Assert.Equal(
            "lookup",
            Assert.IsType<FunctionCallContent>(messages[1].Contents.Single()).Name
        );
        Assert.Equal(
            "call-1",
            Assert.IsType<FunctionResultContent>(messages[2].Contents.Single()).CallId
        );
        Assert.Equal("Found it", messages[3].Text);

        var transcript = new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "reduction"
        );
        var entry = await transcript.AppendAsync(
            Guid.NewGuid(),
            "proposal",
            7,
            JsonSerializer.SerializeToElement(new { text = "retained artifact" }),
            DateTimeOffset.UtcNow,
            Token
        );
        var reducedAgent = Agent(database, client, "reduction", reducer: new LastTurnReducer());
        var reducedSession = await reducedAgent.CreateSessionAsync(Token);
        await reducedAgent.RunAsync("old-context", reducedSession, cancellationToken: Token);
        await reducedAgent.RunAsync("new-context", reducedSession, cancellationToken: Token);
        await reducedAgent.RunAsync("next-context", reducedSession, cancellationToken: Token);
        Assert.DoesNotContain("old-context", client.Inputs[^1], StringComparison.Ordinal);
        Assert.Contains("new-context", client.Inputs[^1], StringComparison.Ordinal);
        await transaction.CommitAsync(Token);

        await using var fresh = Open(connection);
        var visible = Assert.Single(
            await new EfConversationTranscript<DemoContext>(
                fresh,
                fresh.Contexts,
                "demo",
                "reduction"
            ).ReadAsync(cancellationToken: Token)
        );
        Assert.Equal(entry.Id, visible.Id);
        Assert.Equal(7, visible.SchemaVersion);
        Assert.Contains("retained artifact", visible.Payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestoredSessionKey_BlankOrOneOverTheLimit_IsRejectedOnLoadAndStore()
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

        foreach (string invalid in new[] { " ", new string('s', 201) })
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
