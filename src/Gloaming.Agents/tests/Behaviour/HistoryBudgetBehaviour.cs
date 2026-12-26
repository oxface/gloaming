using System.Text;
using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Behaviour;

// The history store's budget in UTF-8 bytes.
// MAAI001: these proofs drive the native load/store hooks directly to control each snapshot.
#pragma warning disable MAAI001
public abstract class HistoryBudgetBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    private const int DefaultSnapshotBudget = 8 * 1024 * 1024;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverBudgetSnapshot_OnStore_IsRejectedBeforeStagingAndTheSelectedSnapshotStays(
        bool reduced
    )
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        ChatMessage[] first = [new(ChatRole.User, "first"), new(ChatRole.Assistant, "kept")];
        const int budget = 4096;
        var provider = BudgetedProvider(database, budget, reduced);
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        await provider.InvokedAsync(new(agent, session, [first[0]], [first[1]]), Token);
        var head = await database.Set<AgentHistorySnapshot>().AsNoTracking().SingleAsync(Token);
        var pending = new DocumentHead { Id = "pending" };
        database.Add(pending);
        ChatMessage oversized = new(ChatRole.Assistant, new string('x', budget));

        var refused = await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(async () =>
            await provider.InvokedAsync(
                new(agent, session, [new(ChatRole.User, "second")], [oversized]),
                Token
            )
        );

        Assert.Equal(budget, refused.MaxBytes);
        Assert.True(refused.Bytes > budget);
        Assert.DoesNotContain(database.ChangeTracker.Entries<AgentHistorySnapshot>(), x =>
            x.State != EntityState.Unchanged
        );
        Assert.Equal(EntityState.Added, database.Entry(pending).State);
        Assert.Equal(
            head.Id,
            Assert.Single(await database.Set<AgentHistorySnapshot>().ToArrayAsync(Token)).Id
        );
        Assert.Empty(await database.Set<DocumentHead>().AsNoTracking().ToArrayAsync(Token));
        Assert.Equal(
            "first|kept",
            string.Join(
                '|',
                (await provider.InvokingAsync(new(agent, session, []), Token)).Select(x => x.Text)
            )
        );

        await provider.InvokedAsync(
            new(agent, session, [new(ChatRole.User, "next")], [new(ChatRole.Assistant, "ok")]),
            Token
        );
        var next = await database
            .Set<AgentHistorySnapshot>()
            .AsNoTracking()
            .SingleAsync(x => x.Id != head.Id, Token);
        Assert.Equal(head.Id, next.ParentId);
    }

    [Fact]
    public async Task OverBudgetSnapshot_InAnAgentRun_IsRejectedAndLeavesNoHistoryRow()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var client = new RecordingClient();
        var agent = new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                ChatHistoryProvider = BudgetedProvider(database, 4096, reduced: false),
            }
        );
        var session = await agent.CreateSessionAsync(Token);

        await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(async () =>
            await agent.RunAsync(new string('x', 4096), session, cancellationToken: Token)
        );

        Assert.Single(client.Inputs);
        Assert.Empty(await database.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task Snapshot_WithinTheBudget_IsStoredAndRestoredAsTheSameNativeJson()
    {
        var connection = await DatabaseAsync();
        var agent = new ChatClientAgent(new RecordingClient());
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Find the Ångström note"),
            new(
                ChatRole.Assistant,
                [
                    new FunctionCallContent(
                        "call-1",
                        "lookup",
                        new Dictionary<string, object?> { ["key"] = "note" }
                    ),
                ]
            ),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]),
            new(ChatRole.Assistant, "Found it"),
        ];
        JsonElement serialized;
        await using (var database = Open(connection))
        {
            var provider = new EfChatHistoryProvider<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "within",
                "editor"
            );
            var session = await agent.CreateSessionAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await provider.InvokedAsync(new(agent, session, [messages[0]], messages[1..]), Token);
            await transaction.CommitAsync(Token);
            serialized = await agent.SerializeSessionAsync(session, cancellationToken: Token);
        }

        await using var fresh = Open(connection);
        var stored = await fresh.Set<AgentHistorySnapshot>().SingleAsync(Token);
        var expected = JsonSerializer.Serialize(
            messages.ToList(),
            AgentAbstractionsJsonUtilities.DefaultOptions
        );
        Assert.Equal(expected, stored.Messages);
        var restored = await new EfChatHistoryProvider<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "within",
            "editor"
        ).InvokingAsync(
            new(
                agent,
                await agent.DeserializeSessionAsync(serialized, cancellationToken: Token),
                []
            ),
            Token
        );
        // Native loading annotates each restored message with its history source; the stored
        // messages themselves carried no additional properties.
        var unannotated = restored
            .Select(x =>
            {
                x.AdditionalProperties = null;
                return x;
            })
            .ToList();
        Assert.Equal(
            expected,
            JsonSerializer.Serialize(unannotated, AgentAbstractionsJsonUtilities.DefaultOptions)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshot_AtTheBudgetOrOneUtf8ByteOver_IsAdmittedOnlyAtTheBudget(bool reduced)
    {
        var connection = await DatabaseAsync();
        ChatMessage[] earlier = [new(ChatRole.User, "earlier"), new(ChatRole.Assistant, "seen")];
        ChatMessage[] turn = [new(ChatRole.User, "price €5"), new(ChatRole.Assistant, "noted €")];
        var snapshot = reduced ? turn : [.. earlier, .. turn];
        var budget = SnapshotBytes(snapshot);
        var text = JsonSerializer.Serialize(
            snapshot.ToList(),
            AgentAbstractionsJsonUtilities.DefaultOptions
        );
        Assert.True(budget > text.Length, "The boundary must be measured in UTF-8 bytes.");
        if (reduced)
            Assert.True(SnapshotBytes([.. earlier, .. turn]) > budget);

        foreach (var maxBytes in new[] { budget - 1, budget })
        {
            await using var database = Open(connection);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var provider = BudgetedProvider(database, maxBytes, reduced);
            var agent = new ChatClientAgent(new RecordingClient());
            var session = await agent.CreateSessionAsync(Token);
            await provider.InvokedAsync(new(agent, session, [earlier[0]], [earlier[1]]), Token);
            var before = await database.Set<AgentHistorySnapshot>().CountAsync(Token);
            var store = () =>
                provider.InvokedAsync(new(agent, session, [turn[0]], [turn[1]]), Token);

            if (maxBytes < budget)
            {
                var refused = await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(
                    async () =>
                        await store()
                );
                Assert.Equal(budget, refused.Bytes);
                Assert.Equal(maxBytes, refused.MaxBytes);
                Assert.Equal(before, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
            }
            else
            {
                await store();
                var stored = await database
                    .Set<AgentHistorySnapshot>()
                    .AsNoTracking()
                    .SingleAsync(x => x.ParentId != null, Token);
                Assert.Equal(text, stored.Messages);
                Assert.Equal(budget, Encoding.UTF8.GetByteCount(stored.Messages));
            }

            await transaction.RollbackAsync(Token);
        }
    }

    [Fact]
    public async Task Snapshot_AtTheDefaultBudgetOrOneByteOver_IsAdmittedOnlyAtEightMiB()
    {
        var connection = await DatabaseAsync();
        var empty = SnapshotBytes([new(ChatRole.User, "")]);
        foreach (var extra in new[] { 1, 0 })
        {
            await using var database = Open(connection);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var provider = new EfChatHistoryProvider<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "default-budget",
                "editor"
            );
            var agent = new ChatClientAgent(new RecordingClient());
            var session = await agent.CreateSessionAsync(Token);
            ChatMessage message = new(
                ChatRole.User,
                new string('x', DefaultSnapshotBudget - empty + extra)
            );
            var store = () => provider.InvokedAsync(new(agent, session, [message], []), Token);

            if (extra > 0)
            {
                var refused = await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(
                    async () =>
                        await store()
                );
                Assert.Equal(DefaultSnapshotBudget + 1, refused.Bytes);
                Assert.Equal(DefaultSnapshotBudget, refused.MaxBytes);
                Assert.Empty(await database.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
            }
            else
            {
                await store();
                Assert.Equal(
                    DefaultSnapshotBudget,
                    (await database.Set<AgentHistorySnapshot>().SingleAsync(Token)).Messages.Length
                );
            }

            await transaction.RollbackAsync(Token);
        }
    }

    [Fact]
    public async Task LargerSnapshot_UnderASmallerBudget_IsRestoredAndTheNextSnapshotIsRejected()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        ChatMessage[] stored = [new(ChatRole.User, "kept"), new(ChatRole.Assistant, "context")];
        await BudgetedProvider(database, 4096, reduced: false)
            .InvokedAsync(new(agent, session, [stored[0]], [stored[1]]), Token);
        var smaller = BudgetedProvider(database, SnapshotBytes(stored) - 1, reduced: false);

        var restored = await smaller.InvokingAsync(new(agent, session, []), Token);
        var refused = await Assert.ThrowsAsync<AgentHistorySnapshotTooLargeException>(async () =>
            await smaller.InvokedAsync(new(agent, session, [new(ChatRole.User, "next")], []), Token)
        );

        Assert.Equal("kept|context", string.Join('|', restored.Select(x => x.Text)));
        Assert.True(refused.Bytes > SnapshotBytes(stored));
        Assert.Single(await database.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task SnapshotBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = Open(Provider.UnreachableConnection);

        var rejected = Assert.Throws<ArgumentOutOfRangeException>(() =>
            BudgetedProvider(database, maxBytes, reduced: false)
        );

        Assert.Equal("maxSnapshotBytes", rejected.ParamName);
    }

    private static EfChatHistoryProvider<DemoContext> BudgetedProvider(
        DemoContext database,
        int maxBytes,
        bool reduced
    ) =>
        new(
            database,
            database.Contexts,
            "demo",
            "budget",
            "editor",
            reduced ? new LastTurnReducer() : null,
            maxSnapshotBytes: maxBytes
        );

    protected static int SnapshotBytes(IEnumerable<ChatMessage> messages) =>
        Encoding.UTF8.GetByteCount(
            JsonSerializer.Serialize(
                messages.ToList(),
                AgentAbstractionsJsonUtilities.DefaultOptions
            )
        );
}
#pragma warning restore MAAI001
