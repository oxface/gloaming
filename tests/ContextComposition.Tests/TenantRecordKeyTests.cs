using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// Row security compares the key of each record with the tenant of the operation. The saved key is
// compared before the save sends a statement; a read is only filtered by the database.
public sealed class TenantRecordKeyTests(PostgreSqlFixture postgres)
{
    private const string Tenant = "tenant:alpha";
    private const string OtherSpelling = "Tenant:Alpha";
    private static readonly JsonElement Payload = JsonElement.Parse("{}");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<Type, string> Keys =>
        new()
        {
            { typeof(AgentHistorySnapshot), nameof(AgentHistorySnapshot.PartitionKey) },
            { typeof(AgentCheckpoint), nameof(AgentCheckpoint.PartitionKey) },
            { typeof(ConversationEntry), nameof(ConversationEntry.PartitionKey) },
            { typeof(ConversationHead), nameof(ConversationHead.PartitionKey) },
            { typeof(AuditRecord), nameof(AuditRecord.TenantKey) },
        };

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task AddedRecord_WithAnotherSpellingOfTheTenant_IsRefusedBeforeAnyStatement(
        Type record,
        string property
    )
    {
        string runtime = await TenantRecords.DeployAsync(postgres, Token);
        await using var operation = await BeginAsync(runtime, OtherSpelling);
        Add(operation, record, OtherSpelling);

        await AssertRefusedAsync(operation, $"{record.Name}.{property}");
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task AddedRecord_WithTheTenantsKey_IsSavedUnderThePolicy(
        Type record,
        string property
    )
    {
        string runtime = await TenantRecords.DeployAsync(postgres, Token);
        await using var operation = await BeginAsync(runtime, Tenant);
        Add(operation, record, Tenant);
        int sent = operation.Statements.Count;

        Assert.Equal(1, await operation.Database.SaveChangesAsync(Token));

        Assert.Equal(sent + 1, operation.Statements.Count);
        var entry = Assert.Single(operation.Database.ChangeTracker.Entries());
        Assert.Equal(Tenant, (await entry.GetDatabaseValuesAsync(Token))?[property]);
    }

    [Fact]
    public async Task ChangedHead_WithAnotherSpellingOfTheTenant_IsRefusedBeforeAnyStatement()
    {
        string runtime = await TenantRecords.DeployAsync(postgres, Token);
        await using var operation = await BeginAsync(runtime, OtherSpelling);
        ChangeHead(operation, OtherSpelling);

        await AssertRefusedAsync(operation, "ConversationHead.PartitionKey");
    }

    // The second append changes the head that the first one added.
    [Fact]
    public async Task Append_OfASecondEntryWithTheTenantsKey_ChangesTheHead()
    {
        string runtime = await TenantRecords.DeployAsync(postgres, Token);
        await using var operation = await BeginAsync(runtime, Tenant);

        await AppendAsync(operation, Tenant);
        await AppendAsync(operation, Tenant);

        var head = await operation
            .Database.Set<ConversationHead>()
            .AsNoTracking()
            .SingleAsync(Token);
        Assert.Equal((Tenant, 2), (head.PartitionKey, head.LastSequence));
    }

    [Fact]
    public async Task TranscriptRead_WithAnotherSpellingOfTheTenant_ReturnsNothing()
    {
        string runtime = await TenantRecords.DeployAsync(postgres, Token);
        await using var operation = await BeginAsync(runtime, Tenant);
        await AppendAsync(operation, Tenant);

        Assert.Single(await Open(operation, Tenant).ReadAsync(cancellationToken: Token));
        Assert.Empty(await Open(operation, OtherSpelling).ReadAsync(cancellationToken: Token));
    }

    private static Task<TenantRecords> BeginAsync(string runtime, string partition) =>
        TenantRecords.BeginAsync(runtime, Tenant, partition, Token);

    private static async Task AssertRefusedAsync(TenantRecords operation, string key)
    {
        int sent = operation.Statements.Count;

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.SaveChangesAsync(Token)
        );

        Assert.Equal(sent, operation.Statements.Count);
        Assert.Contains(key, refusal.Message, StringComparison.Ordinal);
        Assert.Contains("TenantId.Value", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Tenant, refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static EfConversationTranscript<TenantRecordsDatabase> Open(
        TenantRecords operation,
        string partition
    ) =>
        operation
            .Get<ConversationTranscripts<TenantRecordsDatabase>>()
            .Open(partition, "conversation");

    private static Task<ConversationEntry> AppendAsync(TenantRecords operation, string partition) =>
        Open(operation, partition)
            .AppendAsync(Guid.NewGuid(), "note", 1, Payload, DateTimeOffset.UnixEpoch, Token);

    // As an append does for a conversation that has a head.
    private static void ChangeHead(TenantRecords operation, string partition) =>
        operation
            .Database.Attach(
                new ConversationHead
                {
                    PartitionKey = partition,
                    ConversationKey = "conversation",
                    LastSequence = 1,
                }
            )
            .Property(head => head.LastSequence)
            .CurrentValue = 2;

    private static void Add(TenantRecords operation, Type record, string key)
    {
        if (record == typeof(AuditRecord))
            operation
                .Get<EfAudit<TenantRecordsDatabase>>()
                .Stage(
                    new(
                        Guid.NewGuid(),
                        DateTimeOffset.UnixEpoch,
                        new ActorContext(Actor.System(new ActorId("worker"))),
                        "proof",
                        "note.changed",
                        "note",
                        null,
                        1,
                        Payload,
                        tenantKey: key
                    )
                );
        else
            operation.Database.Add(Record(record, key));
    }

    private static object Record(Type record, string key) =>
        record == typeof(AgentHistorySnapshot)
            ? new AgentHistorySnapshot
            {
                PartitionKey = key,
                ConversationKey = "conversation",
                AgentKey = "agent",
                SessionKey = "session",
                Id = "snapshot",
                Messages = "[]",
            }
        : record == typeof(AgentCheckpoint)
            ? new AgentCheckpoint
            {
                PartitionKey = key,
                ConversationKey = "conversation",
                SessionId = "session",
                CheckpointId = "checkpoint",
                Sequence = 1,
                Payload = "{}",
            }
        : record == typeof(ConversationEntry)
            ? new ConversationEntry
            {
                PartitionKey = key,
                ConversationKey = "conversation",
                Id = Guid.NewGuid(),
                Sequence = 1,
                Type = "note",
                SchemaVersion = 1,
                Payload = "{}",
            }
        : new ConversationHead
        {
            PartitionKey = key,
            ConversationKey = "conversation",
            LastSequence = 1,
        };
}
