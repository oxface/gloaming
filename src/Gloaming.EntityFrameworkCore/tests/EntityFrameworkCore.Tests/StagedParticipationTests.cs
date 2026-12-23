using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.EntityFrameworkCore.Tests;

// Connection-free proofs of the lease, pin, latch, requirement and comparison rules, and of the
// direct stored reads' argument rules. Stored reads need a database; the Messaging and Auditing
// PostgreSQL suites prove them for each capability.
public sealed class StagedParticipationTests
{
    private const string ReadCommittedRequired =
        "Use the original active native ReadCommitted transaction, with no ambient or enlisted transaction, for probe operations.";
    private const string InvalidParticipant =
        "Return only Unchanged participants tracked by the saving context, with a defined stored read.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void PooledContext_RentedAgain_StartsFreshAndRejectsTheEarlierParticipationScope()
    {
        var participation = Participation();
        var pool = new PooledDbContextFactory<ProbeContext>(Options());
        var first = pool.CreateDbContext();
        var earlier = participation.For(first);
        var lease = first.ContextId;
        Transactions(first).CurrentTransaction = Transaction();
        earlier.RequireTransaction();
        earlier.Add("earlier");
        first.Dispose();

        var second = pool.CreateDbContext();
        Assert.Same(first, second);
        Assert.NotEqual(lease, second.ContextId);
        Transactions(second).CurrentTransaction = Transaction();
        Assert.Equal(
            "Dispose failed or replaced probe operation state.",
            Assert.Throws<InvalidOperationException>(() => earlier.RequireTransaction()).Message
        );

        var current = participation.For(second);
        Assert.NotSame(earlier, current);
        Assert.Empty(current.Proposals);
        current.RequireTransaction();
        current.Verify();
        Assert.Same(current, participation.For(second));
    }

    [Fact]
    public void NextContextLease_AfterAFailedOne_AcceptsStagingAndVerification()
    {
        var participation = Participation();
        var pool = new PooledDbContextFactory<ProbeContext>(Options());
        using (var first = pool.CreateDbContext())
            participation.For(first).Fail();

        using var second = pool.CreateDbContext();
        Transactions(second).CurrentTransaction = Transaction();
        var scope = participation.For(second);
        scope.RequireTransaction();
        scope.Add("next");
        scope.Verify();
    }

    [Fact]
    public void Participation_AfterAnotherInstanceFails_IsNotLatched()
    {
        using var database = Context();
        Transactions(database).CurrentTransaction = Transaction();
        Participation().For(database).Fail();

        var other = Participation().For(database);
        other.RequireTransaction();
        other.Verify();
    }

    [Fact]
    public void ContextLease_AfterAFailedStagingOperation_IsLatched()
    {
        using var database = Context();
        Transactions(database).CurrentTransaction = Transaction();
        var participation = Participation();
        var scope = participation.For(database);
        scope.RequireTransaction();
        scope.Add("staged");
        scope.Fail();

        AssertLatched(participation, database);
    }

    [Fact]
    public async Task ContextLease_AfterACapabilityRuleRejectsASave_IsLatched()
    {
        using var database = Context();
        Transactions(database).CurrentTransaction = Transaction();
        var participation = Participation(_ =>
            throw new InvalidOperationException("A capability rule rejected the save.")
        );
        var scope = participation.For(database);
        scope.RequireTransaction();
        scope.Add("staged");

        Assert.Equal(
            "A capability rule rejected the save.",
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() => scope.VerifyAsync(Token))
            ).Message
        );

        AssertLatched(participation, database);
    }

    [Fact]
    public async Task ContextLease_AfterACancelledVerification_IsLatched()
    {
        using var database = Context();
        var participation = Participation();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            participation.For(database).VerifyAsync(cancelled.Token)
        );

        AssertLatched(participation, database);
    }

    [Fact]
    public void ContextLease_AfterAFailedTransactionRequirement_IsLatched()
    {
        using var database = Context();
        var participation = Participation();
        Assert.Equal(
            ReadCommittedRequired,
            Assert
                .Throws<InvalidOperationException>(() =>
                    participation.For(database).RequireTransaction()
                )
                .Message
        );

        Transactions(database).CurrentTransaction = Transaction();
        AssertLatched(participation, database);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacedTransaction_OnLaterStagingOrSave_IsRejectedAndLatchesTheContextLease(
        bool save
    )
    {
        using var database = Context();
        var pinned = Transaction();
        Transactions(database).CurrentTransaction = pinned;
        var participation = Participation();
        var scope = participation.For(database);
        Assert.Same(pinned, scope.RequireTransaction());
        scope.Add("staged");
        Assert.Same(pinned, scope.RequireTransaction());
        scope.Verify();

        Transactions(database).CurrentTransaction = Transaction();
        Assert.Equal(
            "Save probe proposals in their original native transaction.",
            Assert
                .Throws<InvalidOperationException>(() =>
                {
                    if (save)
                        scope.Verify();
                    else
                        scope.RequireTransaction();
                })
                .Message
        );

        Transactions(database).CurrentTransaction = pinned;
        AssertLatched(participation, database);
    }

    [Fact]
    public void CapabilityRules_OnASaveWithoutProposals_RunWithoutATransaction()
    {
        using var database = Context();
        int inspected = 0;
        Participation(proposals =>
            {
                Assert.Empty(proposals);
                inspected++;
                return [];
            })
            .For(database)
            .Verify();
        Assert.Equal(1, inspected);
    }

    [Fact]
    public void Transaction_OnASaveWithProposals_IsCheckedBeforeTheCapabilityRules()
    {
        using var database = Context();
        Transactions(database).CurrentTransaction = Transaction();
        var scope = Participation(_ => throw new InvalidOperationException("Rules ran first."))
            .For(database);
        scope.RequireTransaction();
        scope.Add("staged");
        Transactions(database).CurrentTransaction = null;

        Assert.Equal(
            ReadCommittedRequired,
            Assert.Throws<InvalidOperationException>(() => scope.Verify()).Message
        );
    }

    [Fact]
    public void StoredParticipant_WithoutProposalsOrATransaction_IsRejectedOnSave()
    {
        using var database = Context();
        var entry = database.Attach(new Probe { Id = 1 });

        Assert.Equal(
            ReadCommittedRequired,
            Assert
                .Throws<InvalidOperationException>(() =>
                    Participation(_ => [new(entry)]).For(database).Verify()
                )
                .Message
        );
    }

    [Fact]
    public void RuleResult_NullOrHoldingANullParticipant_IsRejected()
    {
        using var database = Context();
        Assert.Equal(
            "Return the Unchanged participants, or none, from the capability's rules.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    Participation(_ => null!).For(database).Verify()
                )
                .Message
        );
        Assert.Equal(
            InvalidParticipant,
            Assert
                .Throws<InvalidOperationException>(() =>
                    Participation(_ => [null!]).For(database).Verify()
                )
                .Message
        );
    }

    [Fact]
    public void CapabilityRules_OnSave_ReceiveTheContextAndReadOnlyProposalsInStagingOrder()
    {
        using var database = Context();
        Transactions(database).CurrentTransaction = Transaction();
        IReadOnlyList<string>? seen = null;
        var rules = new Rules(proposals =>
        {
            seen = proposals;
            return [];
        });
        var scope = new StagedParticipation<string>(
            "probe",
            ParticipationTransaction.NativeReadCommitted,
            rules
        ).For(database);
        scope.RequireTransaction();
        scope.Add("first");
        scope.Add("second");

        scope.Verify();
        Assert.Same(database, rules.Database);
        Assert.Equal(["first", "second"], seen);
        Assert.False(seen is IList<string> { IsReadOnly: false });
    }

    [Theory]
    [InlineData("added")]
    [InlineData("other-context")]
    [InlineData("undefined-read")]
    public void InvalidStoredParticipant_ReturnedByTheRules_IsRejected(string fault)
    {
        using var database = Context();
        using var other = Context();
        StoredParticipant participant = fault switch
        {
            "added" => new(database.Add(new Probe { Id = 1 })),
            "other-context" => new(other.Attach(new Probe { Id = 1 })),
            _ => new(database.Attach(new Probe { Id = 1 }), Read: 0),
        };

        Assert.Equal(
            InvalidParticipant,
            Assert
                .Throws<InvalidOperationException>(() =>
                    Participation(_ => [participant]).For(database).Verify()
                )
                .Message
        );
    }

    [Theory]
    [InlineData("added")]
    [InlineData("deleted")]
    [InlineData("missing")]
    [InlineData("undefined-read")]
    public async Task InvalidStoredParticipant_PassedToADirectStoredRead_IsRejectedBeforeReading(
        string fault
    )
    {
        using var database = Context();
        // A read of the valid first participant would fail on the unreachable host instead.
        StoredParticipant valid = new(database.Attach(new Probe { Id = 1 }));
        StoredParticipant invalid = fault switch
        {
            "added" => new(database.Add(new Probe { Id = 2 })),
            "deleted" => new(database.Remove(database.Attach(new Probe { Id = 3 }).Entity)),
            "undefined-read" => new(database.Attach(new Probe { Id = 4 }), Read: 0),
            _ => null!,
        };

        Assert.Equal(
            "unchanged",
            Assert
                .Throws<ArgumentException>(() =>
                    StoredParticipants.Verify("probe", [valid, invalid])
                )
                .ParamName
        );
        Assert.Equal(
            "unchanged",
            (
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    StoredParticipants.VerifyAsync("probe", [valid, invalid], Token)
                )
            ).ParamName
        );
    }

    [Fact]
    public async Task DirectStoredRead_WithABadArgumentOrCancellation_ThrowsAndAnEmptyListPasses()
    {
        using var database = Context();
        StoredParticipant valid = new(database.Attach(new Probe { Id = 1 }));
        Assert.Equal(
            "name",
            Assert
                .Throws<ArgumentException>(() => StoredParticipants.Verify(" ", [valid]))
                .ParamName
        );
        Assert.Throws<ArgumentNullException>(() => StoredParticipants.Verify("probe", null!));
        StoredParticipants.Verify("probe", []);
        await StoredParticipants.VerifyAsync("probe", [], Token);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StoredParticipants.VerifyAsync("probe", [valid], cancelled.Token)
        );
    }

    [Theory]
    [InlineData("none", false, false, false)]
    [InlineData("disconnected", false, false, false)]
    [InlineData("not-relational", false, false, false)]
    [InlineData("serializable", true, true, false)]
    [InlineData("read-committed", true, true, true)]
    [InlineData("read-committed-ambient", true, false, false)]
    [InlineData("read-committed-enlisted", true, false, false)]
    public void TransactionRequirement_ForATransactionShape_AgreesWithTheRelationalExtensions(
        string shape,
        bool pinned,
        bool native,
        bool readCommitted
    )
    {
        foreach (
            var (requirement, expected) in new[]
            {
                (ParticipationTransaction.Pinned, pinned),
                (ParticipationTransaction.Native, native),
                (ParticipationTransaction.NativeReadCommitted, readCommitted),
            }
        )
        {
            using var database = Context();
            var transactions = Transactions(database);
            transactions.CurrentTransaction = shape switch
            {
                "none" => null,
                "disconnected" => Transaction(connected: false),
                "not-relational" => new CoreTransaction(),
                "serializable" => Transaction(IsolationLevel.Serializable),
                _ => Transaction(),
            };
            using var enlisted = new CommittableTransaction();
            if (shape == "read-committed-enlisted")
                transactions.EnlistedTransaction = enlisted;

            using var ambient =
                shape == "read-committed-ambient"
                    ? new TransactionScope(TransactionScopeOption.RequiresNew)
                    : null;
            Assert.Equal(expected, Relational(database, requirement));
            Assert.Same(
                expected ? transactions.CurrentTransaction : null,
                ParticipationTransactions.Current(database, requirement)
            );

            var scope = new StagedParticipation<string>("probe", requirement, NoRules).For(
                database
            );
            if (expected)
                Assert.Same(transactions.CurrentTransaction, scope.RequireTransaction());
            else
                Assert.Throws<InvalidOperationException>(() => scope.RequireTransaction());
        }
    }

    // EF's wrapper stays current when its native transaction ends underneath it. Each requirement
    // rejects that transaction with its own message, at staging and at save, and latches.
    [Theory]
    [MemberData(nameof(NativelyEndedTransactions))]
    public async Task NativelyEndedTransaction_OnStagingOrSave_IsRejectedAndLatchesTheContextLease(
        ParticipationTransaction requirement,
        string ending,
        string step
    )
    {
        using var database = Context();
        var transaction = Transaction();
        Transactions(database).CurrentTransaction = transaction;
        var participation = new StagedParticipation<string>("probe", requirement, NoRules);
        var scope = participation.For(database);
        if (step != "stage")
        {
            scope.RequireTransaction();
            scope.Add("staged");
        }

        switch (ending)
        {
            case "commit":
                transaction.Instance.Commit();
                break;
            case "rollback":
                transaction.Instance.Rollback();
                break;
            default:
                transaction.Instance.Dispose();
                break;
        }

        Assert.Same(transaction, database.Database.CurrentTransaction);
        Assert.Null(ParticipationTransactions.Current(database, requirement));

        var error = step switch
        {
            "stage" => Assert.Throws<InvalidOperationException>(() => scope.RequireTransaction()),
            "save" => Assert.Throws<InvalidOperationException>(() => scope.Verify()),
            _ => await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope.VerifyAsync(Token)
            ),
        };

        Assert.Equal(RequirementMessage(requirement), error.Message);
        AssertLatched(participation, database);
    }

    public static TheoryData<ParticipationTransaction, string, string> NativelyEndedTransactions()
    {
        TheoryData<ParticipationTransaction, string, string> cases = [];
        foreach (var requirement in Enum.GetValues<ParticipationTransaction>())
        foreach (string ending in new[] { "commit", "rollback", "dispose" })
        foreach (string step in new[] { "stage", "save", "save-async" })
            cases.Add(requirement, ending, step);

        return cases;
    }

    [Fact]
    public void ParticipationArgument_UndefinedBlankOrNull_IsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new StagedParticipation<string>("probe", 0, NoRules)
        );
        using var database = Context();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ParticipationTransactions.Current(database, 0)
        );
        Assert.Throws<ArgumentNullException>(() =>
            ParticipationTransactions.Current(null!, ParticipationTransaction.Pinned)
        );
        Assert.Throws<ArgumentException>(() =>
            new StagedParticipation<string>(" ", ParticipationTransaction.Pinned, NoRules)
        );
        Assert.Equal(
            "rules",
            Assert
                .Throws<ArgumentNullException>(() =>
                    new StagedParticipation<string>("probe", ParticipationTransaction.Pinned, null!)
                )
                .ParamName
        );
    }

    [Fact]
    public void ParticipantValues_ByDefault_MatchReorderedJsonAndEqualBytesButNotAnotherOffset()
    {
        using var database = Context();
        var entry = database.Add(
            new Probe
            {
                Id = 1,
                Document = Json("""{"a":1,"b":[true,null]}"""),
                At = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero),
                Bytes = [1, 2, 3],
                Name = "name",
            }
        );
        var snapshot = entry.CurrentValues.Clone();

        entry.Entity.Document = Json("""{ "b": [true, null], "a": 1 }""");
        entry.Entity.Bytes = [1, 2, 3];
        database.ChangeTracker.DetectChanges();
        Assert.True(ParticipantValues.Matches(entry.CurrentValues, snapshot));

        entry.Entity.Document = Json("""{"a":2,"b":[true,null]}""");
        database.ChangeTracker.DetectChanges();
        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot));

        entry.Entity.Document = Json("""{"a":1,"b":[true,null]}""");
        entry.Entity.At = new DateTimeOffset(2026, 12, 13, 13, 0, 0, TimeSpan.FromHours(1));
        database.ChangeTracker.DetectChanges();
        Assert.Equal(snapshot[nameof(Probe.At)], entry.Entity.At);
        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot));

        entry.Entity.At = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        entry.Entity.Bytes = [1, 2, 4];
        database.ChangeTracker.DetectChanges();
        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot));
    }

    [Fact]
    public void UndefinedJsonElement_ByDefault_DoesNotMatchItselfButAnOverrideCanAcceptIt()
    {
        using var database = Context();
        var entry = database.Add(new Probe { Id = 1 });
        var snapshot = entry.CurrentValues.Clone();

        Assert.Equal(JsonValueKind.Undefined, entry.Entity.Document.ValueKind);
        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot));
        Assert.True(
            ParticipantValues.Matches(
                entry.CurrentValues,
                snapshot,
                new Comparison(
                    (property, _, _) => property.Name == nameof(Probe.Document) ? true : null
                )
            )
        );
    }

    [Fact]
    public void ComparisonOverride_ForSomeProperties_DecidesThemAndDefersTheRestToTheDefault()
    {
        using var database = Context();
        var entry = database.Add(
            new Probe
            {
                Id = 1,
                Document = Json("1"),
                Name = "name",
            }
        );
        var snapshot = entry.CurrentValues.Clone();
        entry.Entity.Name = "NAME";
        database.ChangeTracker.DetectChanges();

        var ignoreCase = new Comparison(
            (property, actual, expected) =>
                property.Name == nameof(Probe.Name)
                    ? string.Equals(
                        (string?)actual,
                        (string?)expected,
                        StringComparison.OrdinalIgnoreCase
                    )
                    : null
        );

        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot));
        Assert.True(ParticipantValues.Matches(entry.CurrentValues, snapshot, ignoreCase));

        entry.Entity.Bytes = [9];
        database.ChangeTracker.DetectChanges();
        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot, ignoreCase));
        Assert.True(
            ParticipantValues.Matches(
                entry.CurrentValues,
                snapshot,
                new Comparison((_, _, _) => true)
            )
        );
        Assert.False(
            ParticipantValues.Matches(
                entry.CurrentValues,
                entry.CurrentValues,
                new Comparison((_, _, _) => false)
            )
        );
    }

    [Fact]
    public void GeneratedValue_WhenItDiffers_IsIgnoredOnlyIfRequested()
    {
        using var database = Context();
        var entry = database.Add(new Probe { Id = 1, Document = Json("1") });
        var snapshot = entry.CurrentValues.Clone();
        entry.Property(probe => probe.Generated).CurrentValue = 42;

        Assert.False(ParticipantValues.Matches(entry.CurrentValues, snapshot));
        Assert.True(ParticipantValues.MatchesExceptGenerated(entry.CurrentValues, snapshot));

        entry.Entity.Name = "changed";
        database.ChangeTracker.DetectChanges();
        Assert.False(ParticipantValues.MatchesExceptGenerated(entry.CurrentValues, snapshot));
    }

    [Fact]
    public void ComparedValues_OfDifferentEntityTypes_AreRejected()
    {
        using var database = Context();
        var probe = database.Add(new Probe { Id = 1 });
        var other = database.Add(new Other { Id = 1 });

        Assert.Throws<ArgumentException>(() =>
            ParticipantValues.Matches(probe.CurrentValues, other.CurrentValues)
        );
    }

    private static void AssertLatched(StagedParticipation<string> participation, DbContext database)
    {
        var scope = participation.For(database);
        Assert.Equal(
            "Dispose failed or replaced probe operation state.",
            Assert.Throws<InvalidOperationException>(() => scope.RequireTransaction()).Message
        );
        Assert.Equal(
            "Dispose failed probe operation state before recovery.",
            Assert.Throws<InvalidOperationException>(() => scope.Verify()).Message
        );
    }

    // The oracle is the relational extension methods the Messaging capabilities used.
    private static bool Relational(DbContext database, ParticipationTransaction requirement)
    {
        if (database.Database.CurrentTransaction is not { } transaction)
            return false;

        DbTransaction native;
        try
        {
            native = transaction.GetDbTransaction();
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        if (native.Connection is null)
            return false;

        if (
            requirement != ParticipationTransaction.Pinned
            && (
                System.Transactions.Transaction.Current is not null
                || database.Database.GetEnlistedTransaction() is not null
            )
        )
            return false;

        return requirement != ParticipationTransaction.NativeReadCommitted
            || native.IsolationLevel == IsolationLevel.ReadCommitted;
    }

    private static string RequirementMessage(ParticipationTransaction requirement) =>
        requirement switch
        {
            ParticipationTransaction.Pinned =>
                "Use the original active native transaction for probe operations.",
            ParticipationTransaction.Native =>
                "Use the original active native transaction, with no ambient or enlisted transaction, for probe operations.",
            _ => ReadCommittedRequired,
        };

    private static StagedParticipation<string> Participation(
        Func<IReadOnlyList<string>, IEnumerable<StoredParticipant>>? inspect = null
    ) =>
        new("probe", ParticipationTransaction.NativeReadCommitted, new Rules(inspect ?? (_ => [])));

    private static readonly Rules NoRules = new(_ => []);

    // Test-only rules and comparisons built from callbacks.
    private sealed class Rules(Func<IReadOnlyList<string>, IEnumerable<StoredParticipant>> inspect)
        : IParticipationRules<string>
    {
        public DbContext? Database { get; private set; }

        public IEnumerable<StoredParticipant> Inspect(
            DbContext database,
            IReadOnlyList<string> proposals
        )
        {
            Database = database;
            return inspect(proposals);
        }
    }

    private sealed class Comparison(
        Func<Microsoft.EntityFrameworkCore.Metadata.IProperty, object?, object?, bool?> matches
    ) : IPropertyComparison
    {
        public bool? Matches(
            Microsoft.EntityFrameworkCore.Metadata.IProperty metadata,
            object? actual,
            object? expected
        ) => matches(metadata, actual, expected);
    }

    private static JsonElement Json(string text) => JsonElement.Parse(text);

    private static DbContextOptions<ProbeContext> Options() =>
        new DbContextOptionsBuilder<ProbeContext>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused")
            .ReplaceService<IDbContextTransactionManager, FakeTransactions>()
            .Options;

    private static ProbeContext Context() => new(Options());

    private static FakeTransactions Transactions(DbContext database) =>
        (FakeTransactions)database.GetService<IDbContextTransactionManager>();

    private static FakeTransaction Transaction(
        IsolationLevel isolation = IsolationLevel.ReadCommitted,
        bool connected = true
    ) => new(new FakeDbTransaction(connected ? new NpgsqlConnection() : null, isolation));

    public sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Probe>(probe =>
            {
                probe.Property(value => value.Id).ValueGeneratedNever();
                probe.Property(value => value.Generated).ValueGeneratedOnAdd();
            });
            modelBuilder.Entity<Other>().Property(value => value.Id).ValueGeneratedNever();
        }
    }

    public sealed class Probe
    {
        public int Id { get; set; }
        public JsonElement Document { get; set; }
        public DateTimeOffset At { get; set; }
        public byte[] Bytes { get; set; } = [];
        public string Name { get; set; } = "";
        public long Generated { get; set; }
    }

    public sealed class Other
    {
        public int Id { get; set; }
    }

    private sealed class FakeTransactions
        : IDbContextTransactionManager,
            ITransactionEnlistmentManager
    {
        public IDbContextTransaction? CurrentTransaction { get; set; }

        public System.Transactions.Transaction? EnlistedTransaction { get; set; }

        public void EnlistTransaction(System.Transactions.Transaction? transaction) =>
            EnlistedTransaction = transaction;

        public IDbContextTransaction BeginTransaction() => throw new NotSupportedException();

        public Task<IDbContextTransaction> BeginTransactionAsync(
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public void CommitTransaction() => throw new NotSupportedException();

        public Task CommitTransactionAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void RollbackTransaction() => throw new NotSupportedException();

        public Task RollbackTransactionAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void ResetState() { }

        public Task ResetStateAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeTransaction(DbTransaction native)
        : IDbContextTransaction,
            IInfrastructure<DbTransaction>
    {
        public Guid TransactionId { get; } = Guid.NewGuid();

        public DbTransaction Instance => native;

        public void Commit() { }

        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Rollback() { }

        public Task RollbackAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CoreTransaction : IDbContextTransaction
    {
        public Guid TransactionId { get; } = Guid.NewGuid();

        public void Commit() { }

        public Task CommitAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Rollback() { }

        public Task RollbackAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Reports a natively ended transaction as Npgsql does: a committed or rolled-back one keeps
    // its connection but refuses its isolation level, and a disposed one refuses both.
    private sealed class FakeDbTransaction(DbConnection? connection, IsolationLevel isolation)
        : DbTransaction
    {
        private bool completed;
        private bool disposed;

        public override IsolationLevel IsolationLevel
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (completed)
                    throw new InvalidOperationException("The transaction has completed.");

                return isolation;
            }
        }

        protected override DbConnection? DbConnection
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return connection;
            }
        }

        public override void Commit() => completed = true;

        public override void Rollback() => completed = true;

        protected override void Dispose(bool disposing)
        {
            disposed = true;
            base.Dispose(disposing);
        }
    }
}
