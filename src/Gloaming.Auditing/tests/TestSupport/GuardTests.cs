using System.Text.Json;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.TestSupport;

// The audit guard's behaviour on each database; each database suite derives it once.
public abstract class GuardTests(TestDatabase provider)
{
    private const string StoredMismatch =
        "An unchanged audit participant must already match stored values in the original transaction.";

    private const string EnvelopeChanged = "Do not change a staged audit envelope.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedDetails_ReplacedByEqualJson_AreAcceptedOnSaveOnlyWithTheSameText(
        bool sameText
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var entry = AuditConsumer.Entry();
        new EfAudit<AuditDatabase>(database).Stage(entry);
        var row = database.ChangeTracker.Entries<AuditRecord>().Single();
        using var replacement = JsonDocument.Parse(
            sameText ? entry.Details.GetRawText() : "{ \"Version\": 4 }"
        );
        Assert.True(JsonElement.DeepEquals(entry.Details, replacement.RootElement));
        Assert.NotEqual(entry.Details, replacement.RootElement);
        row.Property(item => item.Details).CurrentValue = replacement.RootElement.Clone();
        if (!sameText)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
            await transaction.RollbackAsync(Token);
            await AssertEmptyAsync(connection);
            return;
        }

        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal(
            4,
            (await read.Set<AuditRecord>().SingleAsync(Token))
                .Details.GetProperty("Version")
                .GetInt32()
        );
    }

    [Fact]
    public void AuditStaging_WithoutAnAuditModelOrATransaction_IsRejectedBeforeConnecting()
    {
        string unreachable = provider.UnreachableConnection;
        using var bare = new BareDatabase(
            provider.Use(new DbContextOptionsBuilder<BareDatabase>(), unreachable).Options
        );
        Assert.Throws<InvalidOperationException>(() => new EfAudit<BareDatabase>(bare));
        using var mapped = AuditDatabase.Open(provider, unreachable);
        Assert.Throws<InvalidOperationException>(() =>
            new EfAudit<AuditDatabase>(mapped).Stage(AuditConsumer.Entry())
        );
        Assert.Empty(mapped.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedAudit_WithAChangedAction_IsRejectedOnSave(bool synchronous)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
        var row = database.ChangeTracker.Entries<AuditRecord>().Single();
        row.Property(item => item.Action).CurrentValue = "substituted";

        if (synchronous)
            Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );

        await transaction.RollbackAsync(Token);
        await AssertEmptyAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedAudit_AcceptedWithoutBeingSaved_IsRejectedOnSave(bool synchronous)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
        database.ChangeTracker.AcceptAllChanges();
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Pending" });

        var failure = synchronous
            ? Assert.Throws<InvalidOperationException>(() => database.SaveChanges())
            : await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(database));

        Assert.Equal(StoredMismatch, failure.Message);
        Assert.Empty(await database.Set<BusinessRow>().AsNoTracking().ToArrayAsync(Token));
        await transaction.RollbackAsync(Token);
        await AssertEmptyAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedAudit_UndoneByASavepointRollback_IsRejectedOnTheNextSave(
        bool synchronous
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.CreateSavepointAsync("before_audit", Token);
        new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
        await database.SaveChangesAsync(Token);
        Assert.Equal(1, await database.Set<AuditRecord>().CountAsync(Token));
        await transaction.RollbackToSavepointAsync("before_audit", Token);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Pending" });

        var failure = synchronous
            ? Assert.Throws<InvalidOperationException>(() => database.SaveChanges())
            : await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(database));

        Assert.Equal(StoredMismatch, failure.Message);
        Assert.Empty(await database.Set<BusinessRow>().AsNoTracking().ToArrayAsync(Token));
        await transaction.RollbackAsync(Token);
        await AssertEmptyAsync(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedAudit_ReadBackAtTheDatabasePrecision_IsAcceptedOnRepeatedSaves(
        bool reload
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        // JSONB stores the shorter "a" first and renders its own whitespace; PostgreSQL keeps whole
        // microseconds. SQL Server's datetimeoffset and SQLite's text keep all seven digits.
        using var details = JsonDocument.Parse("""{ "longerName": 4, "a": [{"item": 2}, 1] }""");
        var audit = new EfAudit<AuditDatabase>(database);
        var epoch = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        audit.Stage(
            AuditConsumer.Entry(occurredAt: epoch.AddTicks(19), details: details.RootElement)
        );
        audit.Stage(
            AuditConsumer.Entry(occurredAt: epoch.AddTicks(-19), details: details.RootElement)
        );
        await database.SaveChangesAsync(Token);
        if (reload)
        {
            foreach (var tracked in database.ChangeTracker.Entries<AuditRecord>().ToArray())
                await tracked.ReloadAsync(Token);
        }

        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Second save" });
        Assert.Equal(1, database.SaveChanges());
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Third save" });
        Assert.Equal(1, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);

        await using var read = AuditDatabase.Open(provider, connection);
        var retained = (await read.Set<AuditRecord>().ToArrayAsync(Token))
            .OrderBy(row => row.OccurredAt)
            .ToArray();
        // Each database returns a time less than a microsecond from the staged one.
        Assert.Collection(
            retained,
            row => Assert.InRange(row.OccurredAt, epoch.AddTicks(-28), epoch.AddTicks(-10)),
            row => Assert.InRange(row.OccurredAt, epoch.AddTicks(10), epoch.AddTicks(28))
        );
        Assert.All(retained, row =>
            Assert.True(JsonElement.DeepEquals(details.RootElement, row.Details))
        );
        Assert.Equal(2, await read.Set<BusinessRow>().CountAsync(Token));
    }

    // The next save accepts a stored time less than a microsecond from the staged time, on every
    // database, and rejects one a microsecond or more away. The staged time is 19 ticks after
    // PostgreSQL's 2000-01-01 epoch, which PostgreSQL keeps as 10. Each database keeps the stored
    // times exactly, except 9, which PostgreSQL keeps as 0: 9 is the exact one-microsecond
    // boundary on SQL Server and SQLite. Reloaded, the stored time becomes the tracked one, which
    // the check against the staged envelope compares by the same rule.
    [Theory]
    [InlineData(9, false, false)]
    [InlineData(9, true, false)]
    [InlineData(10, false, true)]
    [InlineData(10, true, true)]
    [InlineData(20, false, true)]
    [InlineData(20, true, true)]
    [InlineData(30, false, false)]
    [InlineData(30, true, false)]
    public async Task StoredTime_NearTheStagedTime_IsAcceptedOnlyUnderAMicrosecondAway(
        int storedTicks,
        bool reload,
        bool accepted
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var epoch = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var staged = AuditConsumer.Entry(occurredAt: epoch.AddTicks(19));
        new EfAudit<AuditDatabase>(database).Stage(staged);
        await database.SaveChangesAsync(Token);
        Assert.Equal(
            1,
            await AuditConsumer.ReplaceStoredTimeAsync(
                database,
                provider,
                "accepted_log",
                staged.Id,
                epoch.AddTicks(storedTicks),
                Token
            )
        );
        if (reload)
            await database.ChangeTracker.Entries<AuditRecord>().Single().ReloadAsync(Token);

        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Second save" });
        if (accepted)
        {
            Assert.Equal(1, await database.SaveChangesAsync(Token));
            return;
        }

        Assert.Equal(
            reload ? EnvelopeChanged : StoredMismatch,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    database.SaveChangesAsync(Token)
                )
            ).Message
        );
        Assert.Empty(await database.Set<BusinessRow>().AsNoTracking().ToArrayAsync(Token));
    }

    [Fact]
    public async Task SavedAudit_WithDifferentStoredDetails_IsRejectedOnTheNextSave()
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var staged = AuditConsumer.Entry();
        new EfAudit<AuditDatabase>(database).Stage(staged);
        await database.SaveChangesAsync(Token);
        Assert.Equal(
            1,
            await AuditConsumer.ReplaceStoredDetailsAsync(
                database,
                provider,
                "accepted_log",
                staged.Id,
                Token
            )
        );
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Pending" });

        Assert.Equal(
            StoredMismatch,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    database.SaveChangesAsync(Token)
                )
            ).Message
        );

        Assert.Empty(await database.Set<BusinessRow>().AsNoTracking().ToArrayAsync(Token));
        await transaction.RollbackAsync(Token);
        await AssertEmptyAsync(connection);
    }

    // Once the staging transaction is no longer current, a later save neither reads nor rejects the
    // saved audit.
    [Theory]
    [MemberData(nameof(LaterSaves))]
    public async Task SavedAudit_AfterItsTransactionCommitted_IsNotCheckedOnLaterSaves(
        string later,
        string save
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        var staged = AuditConsumer.Entry();
        await using (var original = await database.Database.BeginTransactionAsync(Token))
        {
            new EfAudit<AuditDatabase>(database).Stage(staged);
            await database.SaveChangesAsync(Token);
            await original.CommitAsync(Token);
        }

        // A stored read of the released audit would now reject the save.
        await using (var other = AuditDatabase.Open(provider, connection))
            Assert.Equal(
                1,
                await AuditConsumer.ReplaceStoredDetailsAsync(
                    other,
                    provider,
                    "accepted_log",
                    staged.Id,
                    Token
                )
            );

        await using var next =
            later == "none" ? null : await database.Database.BeginTransactionAsync(Token);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Later" });
        if (later == "transaction-audit")
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());

        int expected = later == "transaction-audit" ? 2 : 1;
        Assert.Equal(expected, save == "sync" ? database.SaveChanges() : await SaveAsync(database));
        if (next is not null)
        {
            // A repeated save in the later transaction succeeds too.
            database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Repeated" });
            Assert.Equal(1, save == "sync" ? database.SaveChanges() : await SaveAsync(database));
            await next.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal(expected, await read.Set<AuditRecord>().CountAsync(Token));
        Assert.Equal(next is null ? 1 : 2, await read.Set<BusinessRow>().CountAsync(Token));
    }

    public static TheoryData<string, string> LaterSaves()
    {
        TheoryData<string, string> cases = [];
        foreach (string later in new[] { "transaction", "transaction-audit", "none" })
        foreach (string save in new[] { "sync", "async" })
            cases.Add(later, save);

        return cases;
    }

    // The guard doesn't detect that a rollback, or EF's disposal without commit, removed the saved
    // audit; recovery stays the caller's, with a fresh context.
    [Theory]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task SavedAudit_AfterARollback_IsNotRewrittenOrRejectedByALaterSave(string ending)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using (var original = await database.Database.BeginTransactionAsync(Token))
        {
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
            await database.SaveChangesAsync(Token);
            if (ending == "rollback")
                await original.RollbackAsync(Token);
        }

        Assert.Null(database.Database.CurrentTransaction);
        await using var next = await database.Database.BeginTransactionAsync(Token);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Later" });
        Assert.Equal(1, await database.SaveChangesAsync(Token));
        await next.CommitAsync(Token);

        Assert.Equal(
            EntityState.Unchanged,
            database.ChangeTracker.Entries<AuditRecord>().Single().State
        );
        await AssertEmptyAsync(connection);
    }

    // EF tells transactions apart by its wrapper: adopting the same native transaction again gives
    // a new one, so the saved audit counts as no longer current and its stored row isn't read.
    [Fact]
    public async Task SavedAudit_AfterReadoptingTheSameNativeTransaction_IsNotCheckedOnTheNextSave()
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var original = await database.Database.BeginTransactionAsync(Token);
        var native = original.GetDbTransaction();
        var staged = AuditConsumer.Entry();
        new EfAudit<AuditDatabase>(database).Stage(staged);
        await database.SaveChangesAsync(Token);
        Assert.Equal(
            1,
            await AuditConsumer.ReplaceStoredDetailsAsync(
                database,
                provider,
                "accepted_log",
                staged.Id,
                Token
            )
        );

        database.Database.UseTransaction(null);
        var adopted = database.Database.UseTransaction(native);
        Assert.NotSame(original, adopted);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Later" });
        Assert.Equal(1, await database.SaveChangesAsync(Token));
        await database.Database.CommitTransactionAsync(Token);

        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal(
            5,
            (await read.Set<AuditRecord>().SingleAsync(Token))
                .Details.GetProperty("Version")
                .GetInt32()
        );
        Assert.Equal(1, await read.Set<BusinessRow>().CountAsync(Token));
    }

    // A staged audit the rollback left unsaved stays bound to its transaction.
    [Theory]
    [InlineData("transaction")]
    [InlineData("none")]
    public async Task UnsavedAudit_AfterRollback_IsRejectedOnSaveAndAFreshContextSavesANewOne(
        string later
    )
    {
        string connection = await SetupAsync();
        await using (var database = AuditDatabase.Open(provider, connection))
        {
            await using (var original = await database.Database.BeginTransactionAsync(Token))
            {
                new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
                await original.RollbackAsync(Token);
            }

            await using var next =
                later == "none" ? null : await database.Database.BeginTransactionAsync(Token);
            database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Later" });
            Assert.Equal(
                "Save audits in the active native transaction that staged them.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        database.SaveChangesAsync(Token)
                    )
                ).Message
            );
        }

        await using var fresh = AuditDatabase.Open(provider, connection);
        await using (var retry = await fresh.Database.BeginTransactionAsync(Token))
        {
            new EfAudit<AuditDatabase>(fresh).Stage(AuditConsumer.Entry());
            fresh.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Recovered" });
            Assert.Equal(2, await fresh.SaveChangesAsync(Token));
            await retry.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal(1, await read.Set<AuditRecord>().CountAsync(Token));
        Assert.Equal("Recovered", (await read.Set<BusinessRow>().SingleAsync(Token)).Name);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("dispose")]
    [InlineData("commit")]
    [InlineData("rollback")]
    public async Task UnsavedAudit_AfterItsTransactionEnded_IsRejectedOnSave(string ending)
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        var transaction = await database.Database.BeginTransactionAsync(Token);
        new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
        if (ending == "commit")
            await transaction.CommitAsync(Token);
        else if (ending != "dispose")
            await transaction.RollbackAsync(Token);

        await transaction.DisposeAsync();
        await using var replacement =
            ending == "replace" ? await database.Database.BeginTransactionAsync(Token) : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        if (ending != "replace")
            Assert.Throws<InvalidOperationException>(() =>
                new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry())
            );

        await AssertEmptyAsync(connection);
    }

    [Fact]
    public async Task CommittedTransaction_NotYetDisposed_IsRejectedOnStagingAndSave()
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var audit = new EfAudit<AuditDatabase>(database);
        audit.Stage(AuditConsumer.Entry());
        await transaction.CommitAsync(Token);
        Assert.Throws<InvalidOperationException>(() => audit.Stage(AuditConsumer.Entry()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        await AssertEmptyAsync(connection);
    }

    // EF keeps the wrapper current while the native transaction ends underneath it.
    [Theory]
    [MemberData(nameof(NativeEndings))]
    public async Task NativelyEndedTransaction_StillCurrentInEf_IsRejectedOnStagingAndSave(
        string ending,
        string step
    )
    {
        string connection = await SetupAsync();
        await using var database = AuditDatabase.Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var audit = new EfAudit<AuditDatabase>(database);
        if (step != "stage")
            audit.Stage(AuditConsumer.Entry());

        // A saved audit stays bound while EF's wrapper is current, not only an unsaved one.
        if (step.StartsWith("saved-", StringComparison.Ordinal))
        {
            await database.SaveChangesAsync(Token);
            database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Later" });
        }

        var native = transaction.GetDbTransaction();
        switch (ending)
        {
            case "close":
                await database.Database.GetDbConnection().CloseAsync();
                break;
            case "commit":
                await native.CommitAsync(Token);
                break;
            case "rollback":
                await native.RollbackAsync(Token);
                break;
            default:
                await native.DisposeAsync();
                break;
        }

        Assert.Same(transaction, database.Database.CurrentTransaction);
        if (step == "stage")
            Assert.Equal(
                "Audit staging requires an active native EF transaction.",
                Assert
                    .Throws<InvalidOperationException>(() => audit.Stage(AuditConsumer.Entry()))
                    .Message
            );
        else
            Assert.Equal(
                "Save audits in the active native transaction that staged them.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        step.EndsWith("save-async", StringComparison.Ordinal)
                            ? database.SaveChangesAsync(Token)
                            : Task.FromResult(database.SaveChanges())
                    )
                ).Message
            );

        // Only the native commit keeps the audit saved before it; no business row follows it.
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal(
            ending == "commit" && step.StartsWith("saved-", StringComparison.Ordinal) ? 1 : 0,
            await read.Set<AuditRecord>().CountAsync(Token)
        );
        Assert.Empty(await read.Set<BusinessRow>().ToArrayAsync(Token));
    }

    public static TheoryData<string, string> NativeEndings()
    {
        TheoryData<string, string> cases = [];
        foreach (string ending in new[] { "close", "commit", "rollback", "dispose" })
        foreach (
            string step in new[] { "stage", "save", "save-async", "saved-save", "saved-save-async" }
        )
            cases.Add(ending, step);

        return cases;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedAudit_AddedToAnotherContext_IsRejectedOnSave(
        bool differentContextType
    )
    {
        string connection = await SetupAsync();
        await using var first = AuditDatabase.Open(provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        new EfAudit<AuditDatabase>(first).Stage(AuditConsumer.Entry());
        var row = first.ChangeTracker.Entries<AuditRecord>().Single().Entity;
        first.Entry(row).State = EntityState.Detached;
        // A single-writer database admits the second transaction only once the first has ended;
        // the detached row keeps the first context's staging evidence either way.
        if (provider.SingleWriter)
            await firstTransaction.RollbackAsync(Token);

        await using DbContext second = differentContextType
            ? AlternateAuditDatabase.Open(provider, connection)
            : AuditDatabase.Open(provider, connection);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        second.Add(row);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SaveChangesAsync(Token));
        await AssertEmptyAsync(connection);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("edit")]
    [InlineData("delete")]
    public async Task QueriedAudit_AddedAgainEditedOrDeleted_IsRejectedOnSave(string mutation)
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await using (var seed = AuditDatabase.Open(provider, connection))
        {
            await using var transaction = await seed.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(seed).Stage(AuditConsumer.Entry(id));
            await seed.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var database = AuditDatabase.Open(provider, connection);
        await using var attempt = await database.Database.BeginTransactionAsync(Token);
        var row = await database.Set<AuditRecord>().SingleAsync(Token);
        if (mutation == "add")
        {
            database.Entry(row).State = EntityState.Detached;
            database.Add(row);
        }
        else if (mutation == "edit")
            database.Entry(row).Property(item => item.Outcome).CurrentValue = "changed";
        else
            database.Remove(row);

        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        await attempt.RollbackAsync(Token);
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Equal("accepted", (await read.Set<AuditRecord>().SingleAsync(Token)).Outcome);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SavedAudit_WithAConsumerMappedColumn_IsAcceptedOnlyIfThatStoredValueIsUnchanged(
        bool synchronous,
        bool changeStoredNote
    )
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = ExtendedAuditDatabase.Open(provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var staged = AuditConsumer.Entry();
        new EfAudit<ExtendedAuditDatabase>(database).Stage(staged);
        var row = database.ChangeTracker.Entries<AuditRecord>().Single();
        row.Property(ExtendedAuditDatabase.Note).CurrentValue = "kept";
        // PostgreSQL keeps whole microseconds, as for the envelope's OccurredAt; the others keep
        // every tick. The same one-microsecond rule compares it.
        row.Property(ExtendedAuditDatabase.ObservedAt).CurrentValue =
            DateTimeOffset.UnixEpoch.AddTicks(19);
        await database.SaveChangesAsync(Token);
        string changeNote =
            $"UPDATE {provider.Table("operations", "extended_log")} SET note = 'changed' WHERE id = {{0}}";
        if (changeStoredNote)
            Assert.Equal(
                1,
                await database.Database.ExecuteSqlRawAsync(changeNote, [staged.Id], Token)
            );

        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Pending" });
        if (!changeStoredNote)
        {
            // Each mapped column reads back as tracked: the database-filled one exactly and the
            // assigned timestamp within a microsecond.
            Assert.Equal(1, synchronous ? database.SaveChanges() : await SaveAsync(database));
            return;
        }

        var failure = synchronous
            ? Assert.Throws<InvalidOperationException>(() => database.SaveChanges())
            : await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(database));
        Assert.Equal(StoredMismatch, failure.Message);
        Assert.Empty(await database.Set<BusinessRow>().AsNoTracking().ToArrayAsync(Token));
    }

    private async Task<string> SetupAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var database = AuditDatabase.Open(provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    private async Task AssertEmptyAsync(string connection)
    {
        await using var read = AuditDatabase.Open(provider, connection);
        Assert.Empty(await read.Set<AuditRecord>().ToArrayAsync(Token));
    }

    private static Task<int> SaveAsync(DbContext database) => database.SaveChangesAsync(Token);
}
