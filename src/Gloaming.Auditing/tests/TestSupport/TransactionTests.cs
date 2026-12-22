using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Json;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.TestSupport;

// Audit storage and its transaction on each database; each database suite derives it once.
public abstract class TransactionTests(TestDatabase provider)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected TestDatabase Provider => provider;

    [Fact]
    public async Task SubjectTimeline_OfOneItem_ExcludesOtherItemsAndGlobalEntries()
    {
        string connection = await SetupAsync();
        Guid earlier = Guid.Parse("00000000-0000-0000-0000-000000000001");
        Guid later = Guid.Parse("00000000-0000-0000-0000-000000000002");
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var audit = new EfAudit<AuditDatabase>(database);
            audit.Stage(AuditConsumer.Entry(later));
            audit.Stage(AuditConsumer.Entry(earlier));
            audit.Stage(AuditConsumer.Entry(subjectKey: "document:other"));
            audit.Stage(
                AuditConsumer.Entry(
                    attribution: new ActorContext(Actor.System(new ActorId("maintenance"))),
                    subjectKey: null
                )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(provider, connection);
        var item = read.Set<AuditRecord>()
            .Where(row =>
                row.TenantKey == null
                && row.SubjectType == "document"
                && row.SubjectKey == "document:9"
            );
        Guid[] timeline;
        if (provider.TranslatesDateTimeOffsetOrdering)
            timeline = await item.OrderBy(row => row.OccurredAt)
                .ThenBy(row => row.Id)
                .Select(row => row.Id)
                .ToArrayAsync(Token);
        else
        {
            // EF's SQLite provider stores the occurrence time as text: it translates equality
            // but neither a range comparison nor an ordering, so the reader orders in memory.
            var occurredAt = (await item.FirstAsync(Token)).OccurredAt;
            Assert.NotEmpty(
                await item.Where(row => row.OccurredAt == occurredAt).ToArrayAsync(Token)
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                item.Where(row => row.OccurredAt > occurredAt).ToArrayAsync(Token)
            );
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                item.OrderBy(row => row.OccurredAt).ToArrayAsync(Token)
            );
            timeline =
            [
                .. (await item.ToArrayAsync(Token))
                    .OrderBy(row => row.OccurredAt)
                    .ThenBy(row => row.Id)
                    .Select(row => row.Id),
            ];
        }

        Assert.Equal([earlier, later], timeline);
        var global = await read.Set<AuditRecord>()
            .SingleAsync(row => row.SubjectKey == null, Token);
        Assert.Equal(ActorKind.System, global.ActorKind);
        Assert.Null(global.SubjectKey);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task StagedAudit_AndBusinessChange_ArePersistedOnlyByAnExplicitCommit(
        string ending
    )
    {
        string connection = await SetupAsync();
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(
                AuditConsumer.Entry(reasonCode: "customer-request")
            );
            database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Before" });
            Assert.Equal((0, 0), await CountsAsync(connection));

            await database.SaveChangesAsync(Token);
            Assert.Equal((0, 0), await CountsAsync(connection));
            (await database.Set<BusinessRow>().SingleAsync(Token)).Name = "After";
            await database.SaveChangesAsync(Token);
            if (ending == "commit")
                await transaction.CommitAsync(Token);
            else if (ending == "rollback")
                await transaction.RollbackAsync(Token);
        }

        Assert.Equal(ending == "commit" ? (1, 1) : (0, 0), await CountsAsync(connection));
        if (ending == "commit")
        {
            await using var read = AuditDatabase.Open(provider, connection);
            Assert.Equal("After", (await read.Set<BusinessRow>().SingleAsync(Token)).Name);
            var audit = await read.Set<AuditRecord>().SingleAsync(Token);
            Assert.Equal(ActorKind.Human, audit.ActorKind);
            Assert.Equal("person:7", audit.ActorKey);
            Assert.Null(audit.InitiatorKind);
            Assert.Null(audit.TenantKey);
            Assert.Equal("customer-request", audit.ReasonCode);
            Assert.Equal(7, audit.OccurredAt.Hour);
            Assert.Equal(4, audit.Details.GetProperty("Version").GetInt32());
        }
    }

    [Fact]
    public async Task Attribution_WithEqualActorKeys_IsStoredWithDistinctKindsAndItsInitiator()
    {
        string connection = await SetupAsync();
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var audit = new EfAudit<AuditDatabase>(database);
            audit.Stage(
                AuditConsumer.Entry(attribution: new ActorContext(Actor.Human(new ActorId("same"))))
            );
            audit.Stage(
                AuditConsumer.Entry(
                    attribution: new ActorContext(
                        Actor.System(new ActorId("same")),
                        Actor.Human(new ActorId("original"))
                    )
                )
            );
            audit.Stage(
                AuditConsumer.Entry(attribution: new ActorContext(Actor.Anonymous, Actor.Anonymous))
            );
            // Exercise the consumer's synchronous override too.
            database.SaveChanges();
            await transaction.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(provider, connection);
        var rows = await read.Set<AuditRecord>().ToArrayAsync(Token);
        Assert.Equal(3, rows.Length);
        Assert.Null(Assert.Single(rows, row => row.ActorKind == ActorKind.Human).InitiatorKind);
        var worker = Assert.Single(rows, row => row.ActorKind == ActorKind.System);
        Assert.Equal("same", worker.ActorKey);
        Assert.Equal(ActorKind.Human, worker.InitiatorKind);
        Assert.Equal("original", worker.InitiatorKey);
        var anonymous = Assert.Single(rows, row => row.ActorKind == ActorKind.Anonymous);
        Assert.Null(anonymous.ActorKey);
        Assert.Equal(ActorKind.Anonymous, anonymous.InitiatorKind);
        Assert.Null(anonymous.InitiatorKey);
    }

    [Theory]
    [InlineData("audit")]
    [InlineData("business")]
    [InlineData("cancel")]
    public async Task EarlierSave_AfterALaterSaveFails_RollsBackWithTheCallerTransaction(
        string fault
    )
    {
        string connection = await SetupAsync();
        if (fault == "audit")
        {
            await using var setup = AuditDatabase.Open(provider, connection);
            await setup.Database.ExecuteSqlRawAsync(
                provider.RejectInsertsSql("operations", "accepted_log", "fault"),
                Token
            );
        }

        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "First save" });
            await database.SaveChangesAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
            if (fault == "business")
                (await database.Set<BusinessRow>().SingleAsync(Token)).Name = "";

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            if (fault == "cancel")
                await cancellation.CancelAsync();

            if (fault == "cancel")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    database.SaveChangesAsync(cancellation.Token)
                );
            else
                await Assert.ThrowsAsync<DbUpdateException>(() =>
                    database.SaveChangesAsync(cancellation.Token)
                );
            await transaction.RollbackAsync(CancellationToken.None);
        }

        Assert.Equal((0, 0), await CountsAsync(connection));
        await using var recovered = AuditDatabase.Open(provider, connection);
        if (fault == "audit")
            await recovered.Database.ExecuteSqlRawAsync(
                provider.AllowInsertsSql("operations", "accepted_log", "fault"),
                Token
            );

        await using var retry = await recovered.Database.BeginTransactionAsync(Token);
        recovered.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Recovered" });
        new EfAudit<AuditDatabase>(recovered).Stage(AuditConsumer.Entry());
        await recovered.SaveChangesAsync(Token);
        await retry.CommitAsync(Token);
        Assert.Equal((1, 1), await CountsAsync(connection));
    }

    [Theory]
    [InlineData("depth")]
    [InlineData("size")]
    public async Task Details_AtTheAdmissionLimits_AreStoredAndReadBack(string limit)
    {
        string connection = await SetupAsync();
        var details =
            limit == "depth"
                ? AuditConsumer.NestedArrays(64)
                : AuditConsumer.Sized(JsonAdmission.DefaultMaximumBytes);
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry(details: details));
            await database.SaveChangesAsync(Token);
            // The next save reads the stored row back and compares it with the tracked one.
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(provider, connection);
        var stored = await read.Set<AuditRecord>().SingleAsync(Token);
        Assert.True(JsonElement.DeepEquals(details, stored.Details));
    }

    // Staging bounds details by the UTF-8 bytes of their JSON text, 1 MiB unless the store is
    // configured with another budget. One byte more is refused before anything is staged, so
    // the same context then stages and saves details of exactly the budget.
    [Theory]
    [InlineData(null)]
    [InlineData(64)]
    public async Task Details_AtTheSizeBudgetOrOneByteOver_AreStagedOnlyAtTheBudget(int? configured)
    {
        string connection = await SetupAsync();
        int budget = configured ?? JsonAdmission.DefaultMaximumBytes;
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new EfAudit<AuditDatabase>(database, 0)
            );
            var audit = configured is { } set
                ? new EfAudit<AuditDatabase>(database, set)
                : new EfAudit<AuditDatabase>(database);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var refused = Assert.Throws<JsonException>(() =>
                audit.Stage(AuditConsumer.Entry(details: AuditConsumer.Sized(budget + 1)))
            );
            Assert.Equal(
                $"The audit details value exceeds {budget} bytes of JSON text.",
                refused.Message
            );
            Assert.Empty(database.ChangeTracker.Entries<AuditRecord>());

            audit.Stage(AuditConsumer.Entry(details: AuditConsumer.Sized(budget)));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal((0, 1), await CountsAsync(connection));
    }

    // The widest admitted text, 256 code units of three-byte UTF-8 in every text column, is
    // stored unchanged and fits the subject-timeline index. On PostgreSQL its three text columns
    // take 2,304 bytes of the 2,704-byte B-tree entry limit, so the insert itself is the proof.
    [Fact]
    public async Task EnvelopeText_AtTheLengthLimit_RoundTripsThroughTheSubjectTimelineIndex()
    {
        string connection = await SetupAsync();
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(
                new AuditEntry(
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    new ActorContext(Actor.Anonymous),
                    Widest,
                    Widest,
                    Widest,
                    Widest,
                    Widest,
                    1,
                    JsonSerializer.SerializeToElement(new { version = 1 }),
                    Widest,
                    Widest
                )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(provider, connection);
        var stored = await read.Set<AuditRecord>().SingleAsync(Token);
        Assert.All(
            new[]
            {
                stored.Source,
                stored.Action,
                stored.SubjectType,
                stored.SubjectKey,
                stored.Outcome,
                stored.ReasonCode,
                stored.TenantKey,
            },
            value => Assert.Equal(Widest, value)
        );
    }

    [Fact]
    public async Task AuditId_AlreadyStored_FailsTheDatabaseUniqueConstraintOnSave()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await using (var first = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await first.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(first).Stage(AuditConsumer.Entry(id));
            await first.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var second = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await second.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(second).Stage(AuditConsumer.Entry(id));
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                second.SaveChangesAsync(Token)
            );
            Assert.True(
                provider.IsUniqueViolation(
                    Assert.IsAssignableFrom<System.Data.Common.DbException>(failure.InnerException)
                )
            );
        }

        Assert.Equal((0, 1), await CountsAsync(connection));
    }

    // Distinct CJK ideographs, so indexed values do not compress below a database's entry limit.
    protected static string Widest { get; } = string.Create(256, 0, (characters, _) =>
        {
            for (int index = 0; index < characters.Length; index++)
                characters[index] = (char)(0x4E00 + (index * 7919 % 20000));
        });

    protected async Task<string> SetupAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = AuditDatabase.Open(provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    private async Task<(int Business, int Audit)> CountsAsync(string connection)
    {
        await using var read = AuditDatabase.Open(provider, connection);
        return (
            await read.Set<BusinessRow>().CountAsync(Token),
            await read.Set<AuditRecord>().CountAsync(Token)
        );
    }
}
