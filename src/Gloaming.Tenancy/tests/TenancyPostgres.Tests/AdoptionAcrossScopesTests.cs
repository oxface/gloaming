using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// Adoption by a context of another operation scope of the same application, as when one transaction
// holds several units of work that each have a scope of their own.
public sealed class AdoptionAcrossScopesTests(PostgreSqlFixture postgres)
{
    private const string SettingSql = """
        SELECT NULLIF(current_setting('consumer.partition_key', true), '') AS "Value"
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // In the reused cases Npgsql gives the transaction the native object of an earlier one on the
    // same connection. The joining contexts come from their own scope's registration, or are built
    // on the owner's connection.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ScopesOfTheOwnersTenant_JoiningOneAfterAnother_WorkOnlyOnTheTenantsRows(
        bool reused,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var owner = new AdoptionOperation(proof, ProofDatabase.Alpha))
        {
            await owner.Notes.Database.OpenConnectionAsync(Token);
            var connection = owner.Notes.Database.GetDbConnection();
            await using var transaction = await BeginAsync(owner.Notes, reused);
            var native = transaction.GetDbTransaction();

            await using (var first = owner.Another(ProofDatabase.Alpha))
            {
                first.Notes.Database.SetDbConnection(connection);
                await UseAsync(first.Notes, native, asynchronous);
                Assert.Equal(
                    ["Alpha"],
                    await first
                        .Notes.Notes.IgnoreQueryFilters()
                        .Select(row => row.Body)
                        .ToArrayAsync(Token)
                );
                Assert.Equal(
                    1,
                    await first.Notes.Database.ExecuteSqlRawAsync(
                        "UPDATE workspace.\"Owned Notes\" SET body = body || ' seen'",
                        Token
                    )
                );
                first.Notes.Notes.Add(
                    new Note { Partition = ProofDatabase.Alpha, Body = "Joined" }
                );
                await first.Notes.SaveChangesAsync(Token);
            }

            // The first scope is gone, and the transaction is still its owner's.
            await using (var second = owner.Another(ProofDatabase.Alpha))
            await using (var journal = second.Adopting<JournalDatabase>(connection))
            {
                await UseAsync(journal, native, asynchronous);
                journal.Entries.Add(
                    new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Joined" }
                );
                await journal.SaveChangesAsync(Token);
                Assert.Equal(2, await journal.Entries.IgnoreQueryFilters().CountAsync(Token));
            }

            Assert.Same(transaction, owner.Notes.Database.CurrentTransaction);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(
            ["Alpha seen", "Beta", "Joined"],
            await proof.AdminScalarAsync<string[]>(
                "SELECT array_agg(body ORDER BY body) FROM workspace.\"Owned Notes\"",
                Token
            )
        );
        Assert.Equal(
            ["Alpha", "Beta", "Joined"],
            await proof.AdminScalarAsync<string[]>(
                "SELECT array_agg(text ORDER BY text) FROM workspace.journal",
                Token
            )
        );
    }

    // Each mode offers a transaction whose setting equals the owner's tenant, to a context that must
    // not join it:
    // tenant: the joining scope has another tenant;
    // unset, tenantless: the joining scope has no tenant;
    // application: the joining scope has the tenant and is one of another service provider;
    // raw: the caller began the transaction on the connection and set the tenant itself.
    // In the reused cases an earlier transaction that a selected context began had the same native
    // object.
    [Theory]
    [InlineData("tenant", false, true)]
    [InlineData("tenant", true, false)]
    [InlineData("unset", false, true)]
    [InlineData("unset", true, false)]
    [InlineData("tenantless", false, true)]
    [InlineData("tenantless", true, false)]
    [InlineData("application", false, true)]
    [InlineData("application", true, false)]
    [InlineData("raw", false, true)]
    [InlineData("raw", true, false)]
    public async Task IneligibleJoin_FromAnotherScope_IsRejectedAndLeavesTheTransactionUsable(
        string mode,
        bool reused,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var owner = new AdoptionOperation(proof, ProofDatabase.Alpha))
        {
            await owner.Notes.Database.OpenConnectionAsync(Token);
            var connection = (NpgsqlConnection)owner.Notes.Database.GetDbConnection();
            if (reused)
            {
                await using var earlier = await owner.Notes.Database.BeginTransactionAsync(Token);
                await earlier.CommitAsync(Token);
            }

            await using var raw = mode == "raw" ? await BeginRawAsync(connection) : null;
            await using var transaction = raw is null
                ? await owner.Notes.Database.BeginTransactionAsync(Token)
                : null;
            var native = transaction?.GetDbTransaction() ?? raw!;
            await using var joining =
                mode == "application"
                    ? new AdoptionOperation(proof, ProofDatabase.Alpha)
                    : owner.Another(
                        mode switch
                        {
                            "tenant" => ProofDatabase.Beta,
                            "unset" => null,
                            "tenantless" => "tenantless",
                            _ => ProofDatabase.Alpha,
                        }
                    );
            await using var journal = joining.Adopting<JournalDatabase>(connection);

            AssertRejected(
                await Record.ExceptionAsync(() => UseAsync(journal, native, asynchronous))
            );

            Assert.Null(journal.Database.CurrentTransaction);
            AssertRejected(
                await Record.ExceptionAsync(() =>
                    journal.Database.ExecuteSqlRawAsync("DELETE FROM workspace.journal", Token)
                )
            );
            Assert.Equal(ProofDatabase.Alpha, await SettingAsync(connection, native));
            if (transaction is null)
                await raw!.CommitAsync(Token);
            else
            {
                owner.Notes.Notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Own" });
                await owner.Notes.SaveChangesAsync(Token);
                await transaction.CommitAsync(Token);
            }
        }

        Assert.Equal(2L, await CountAsync(proof, "journal"));
        Assert.Equal(mode == "raw" ? 2L : 3L, await CountAsync(proof, "\"Owned Notes\""));
    }

    // The transaction that follows on the connection has the ended one's native object and carries
    // the tenant, so only the ended lifetime rejects the scope that joined before and a new one.
    [Theory]
    [InlineData("commit", true)]
    [InlineData("rollback", false)]
    [InlineData("dispose", true)]
    [InlineData("dispose", false)]
    [InlineData("dispose context", true)]
    [InlineData("dispose context", false)]
    public async Task EndedTransaction_ForARetainedAndANewJoinFromOtherScopes_IsRejected(
        string end,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);
        await using var owner = new AdoptionOperation(proof, ProofDatabase.Alpha);
        await using var notes = owner.Adopting<ConsumerDatabase>(connection);
        var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        await using var joined = owner.Another(ProofDatabase.Alpha);
        await using var retained = joined.Adopting<JournalDatabase>(connection);
        await UseAsync(retained, native, asynchronous);

        await (
            end switch
            {
                "commit" => transaction.CommitAsync(Token),
                "rollback" => transaction.RollbackAsync(Token),
                "dispose" => transaction.DisposeAsync().AsTask(),
                _ => notes.DisposeAsync().AsTask(),
            }
        );

        await using var next = await BeginRawAsync(connection);
        Assert.Same(native, next);
        retained.Entries.Add(new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Stale" });
        AssertRejected(
            asynchronous
                ? await Record.ExceptionAsync(() => retained.SaveChangesAsync(Token))
                : Record.Exception(() => retained.SaveChanges())
        );
        AssertRejected(
            await Record.ExceptionAsync(() =>
                retained.Entries.IgnoreQueryFilters().CountAsync(Token)
            )
        );
        await using var late = owner.Another(ProofDatabase.Alpha);
        await using var journal = late.Adopting<JournalDatabase>(connection);
        AssertRejected(await Record.ExceptionAsync(() => UseAsync(journal, native, asynchronous)));
        Assert.Null(journal.Database.CurrentTransaction);
        await next.CommitAsync(Token);
        Assert.Equal(2L, await CountAsync(proof, "journal"));
    }

    // A transaction that ended behind EF leaves the owner's context with an EF transaction whose
    // native object goes with the physical connection to the next lease. A scope that works there
    // must not find the owner's transaction, although EF still calls it current.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transaction_WhosePhysicalConnectionHasANewLease_IsRejected(bool asynchronous)
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var owner = new AdoptionOperation(proof, ProofDatabase.Alpha);
        await using var closed = new NpgsqlConnection(proof.Runtime);
        await closed.OpenAsync(Token);
        await using var notes = owner.Adopting<ConsumerDatabase>(closed);
        var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        await native.DisposeAsync();
        await closed.CloseAsync();

        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);
        await using var next = await BeginRawAsync(connection);
        Assert.Same(native, next);
        Assert.Same(transaction, notes.Database.CurrentTransaction);
        await using var joining = owner.Another(ProofDatabase.Alpha);
        await using var journal = joining.Adopting<JournalDatabase>(connection);

        AssertRejected(await Record.ExceptionAsync(() => UseAsync(journal, native, asynchronous)));

        Assert.Null(journal.Database.CurrentTransaction);
        await next.RollbackAsync(Token);
    }

    // A unit of work that changes the setting inside its savepoint: until the rollback the next
    // scope can't join, and after it the owner's tenant is in force again.
    [Fact]
    public async Task TenantSetting_ChangedByAJoinedScopeInsideASavepoint_IsTheOwnersAfterTheRollback()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var owner = new AdoptionOperation(proof, ProofDatabase.Alpha))
        {
            await using var transaction = await owner.Notes.Database.BeginTransactionAsync(Token);
            var connection = (NpgsqlConnection)owner.Notes.Database.GetDbConnection();
            var native = transaction.GetDbTransaction();
            await using var following = owner.Another(ProofDatabase.Alpha);
            await using var next = following.Adopting<JournalDatabase>(connection);
            await native.SaveAsync("unit", Token);
            await using (var changing = owner.Another(ProofDatabase.Alpha))
            await using (var journal = changing.Adopting<JournalDatabase>(connection))
            {
                await UseAsync(journal, native, asynchronous: true);
                await journal.Database.ExecuteSqlAsync(
                    $"SELECT set_config({ProofDatabase.Setting}, {ProofDatabase.Beta}, true)",
                    Token
                );
                await journal.Database.ExecuteSqlAsync(
                    $"INSERT INTO workspace.journal (id, partition_key, text) VALUES ({Guid.NewGuid()}, {ProofDatabase.Beta}, 'Foreign')",
                    Token
                );
            }

            AssertRejected(
                await Record.ExceptionAsync(() => UseAsync(next, native, asynchronous: true))
            );
            Assert.Null(next.Database.CurrentTransaction);
            await native.RollbackAsync("unit", Token);

            Assert.Equal(ProofDatabase.Alpha, await SettingAsync(connection, native));
            await UseAsync(next, native, asynchronous: true);
            Assert.Equal(
                ["Alpha"],
                await next.Entries.IgnoreQueryFilters().Select(row => row.Text).ToArrayAsync(Token)
            );
            next.Entries.Add(new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Next" });
            await next.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(
            ["Alpha", "Beta", "Next"],
            await proof.AdminScalarAsync<string[]>(
                "SELECT array_agg(text ORDER BY text) FROM workspace.journal",
                Token
            )
        );
    }

    // Turns of two tenants share the record and a few physical connections, so native objects pass
    // from one tenant's transaction to the other's while other turns begin and end. An entry lost
    // to a concurrent change, or collected while its transaction is open, would refuse the join.
    [Fact]
    public async Task ScopesOfTwoTenants_JoiningAtTheSameTime_JoinOnlyTheirOwnTenantsTransaction()
    {
        const int lanes = 6;
        const int turns = 40;
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        string runtime = new NpgsqlConnectionStringBuilder(proof.Runtime)
        {
            MaxPoolSize = lanes / 2,
        }.ConnectionString;
        await using var application = new AdoptionOperation(proof, ProofDatabase.Alpha);
        try
        {
            await Task.WhenAll(
                Enumerable
                    .Range(0, lanes)
                    .Select(lane =>
                        Task.Run(
                            async () =>
                            {
                                for (int turn = 0; turn < turns; turn++)
                                    await TurnAsync(application, runtime, lane, turn);
                            },
                            Token
                        )
                    )
            );
        }
        finally
        {
            await using var pool = new NpgsqlConnection(runtime);
            NpgsqlConnection.ClearPool(pool);
        }

        // Every third turn commits one row for its own tenant.
        const int committed = lanes * (turns / 3 + 1);
        Assert.Equal(2L + committed, await CountAsync(proof, "journal"));
        Assert.Equal(
            2L + committed,
            await proof.AdminScalarAsync<long>(
                "SELECT count(*) FROM workspace.journal WHERE text IN (partition_key, 'Alpha', 'Beta')",
                Token
            )
        );
    }

    // The late end of a transaction can meet the begin of the next one on the same native object. It
    // must end its own entry only.
    [Fact]
    public async Task NextTransaction_BegunWhileThePreviousOneEnds_StaysRecorded()
    {
        const int rounds = 20_000;
        await using var native = new ReusedTransaction();
        var lifetimes = new RlsTransactionLifetimes();
        var begun = Enumerable
            .Range(0, rounds)
            .Select(_ => new RlsTransactionLifetime(native, Guid.NewGuid(), null!, "", ""))
            .ToArray();
        lifetimes.Began(begun[0]);
        int lost = 0;
        using var together = new Barrier(participantCount: 2, barrier =>
        {
            // Odd phases follow the race, and even ones only line both threads up.
            long round = barrier.CurrentPhaseNumber / 2 + 1;
            if (barrier.CurrentPhaseNumber % 2 == 1)
                lost += ReferenceEquals(lifetimes.Find(native), begun[round]) ? 0 : 1;
        });

        await Task.WhenAll(
            Task.Run(() => Race(index => lifetimes.Ended(begun[index - 1])), Token),
            Task.Run(() => Race(index => lifetimes.Began(begun[index])), Token)
        );

        Assert.Equal(0, lost);

        void Race(Action<int> step)
        {
            for (int index = 1; index < rounds; index++)
            {
                together.SignalAndWait(Token);
                step(index);
                together.SignalAndWait(Token);
            }
        }
    }

    // Npgsql keeps the native object for as long as the physical connection. When nobody commits or
    // rolls back, nothing ends the entry, and it must not keep the owner's context until the
    // connection's next transaction.
    [Fact]
    public async Task OwnersContext_AfterItsScopeEndedWithoutCommitOrRollback_IsNotKeptByTheRecord()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var application = new AdoptionOperation(proof, ProofDatabase.Alpha);
        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);

        // EF keeps the options of the first context of a type, so the one under test is the second.
        await AbandonAsync(application, connection);
        var (context, native) = await AbandonAsync(application, connection);

        Assert.Equal(0, await AliveAsync([context]));
        await using var next = await connection.BeginTransactionAsync(Token);
        Assert.Same(native, next);
    }

    // The same in a scope that lives on, such as a worker's, with a physical connection for each
    // context, so that no later transaction replaces an entry.
    [Fact]
    public async Task OwnersContexts_DisposedWithoutCommitOrRollbackInALivingScope_AreNotKeptByTheScope()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var living = new AdoptionOperation(proof, ProofDatabase.Alpha);

        // EF keeps the options of the first context of a type, so the ones under test follow it.
        await AbandonAsync(living, proof);
        var contexts = new List<WeakReference>();
        for (int count = 0; count < 6; count++)
            contexts.Add(await AbandonAsync(living, proof));

        Assert.Equal(0, await AliveAsync(contexts));
        Assert.NotNull(living.Notes.Model);
    }

    // Counts the contexts that are still reachable. A thread can hold a stale reference for a
    // moment, so it collects until none is left, and gives up only after a time that a loaded
    // machine doesn't need.
    private static async Task<int> AliveAsync(IReadOnlyList<WeakReference> contexts)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(30); )
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (!contexts.Any(context => context.IsAlive))
                return 0;

            await Task.Delay(20, Token);
        }

        return contexts.Count(context => context.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> AbandonAsync(
        AdoptionOperation living,
        ProofDatabase proof
    )
    {
        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);
        await using (var notes = living.Adopting<ConsumerDatabase>(connection))
        {
            await using var transaction = await notes.Database.BeginTransactionAsync(Token);
            NpgsqlConnection.ClearPool(connection);
            return new WeakReference(notes);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Context, DbTransaction Native)> AbandonAsync(
        AdoptionOperation application,
        NpgsqlConnection connection
    )
    {
        await using var owner = application.Another(ProofDatabase.Alpha);
        await using var notes = owner.Adopting<ConsumerDatabase>(connection);
        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        return (new WeakReference(notes), transaction.GetDbTransaction());
    }

    private static async Task TurnAsync(
        AdoptionOperation application,
        string runtime,
        int lane,
        int turn
    )
    {
        bool alpha = (lane + turn) % 2 == 0;
        string tenant = alpha ? ProofDatabase.Alpha : ProofDatabase.Beta;
        await using var connection = new NpgsqlConnection(runtime);
        await connection.OpenAsync(Token);
        await using var owner = application.Another(tenant);
        await using var notes = owner.Adopting<ConsumerDatabase>(connection);
        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();

        await using var other = application.Another(
            alpha ? ProofDatabase.Beta : ProofDatabase.Alpha
        );
        await using var foreign = other.Adopting<JournalDatabase>(connection);
        AssertRejected(
            await Record.ExceptionAsync(() => UseAsync(foreign, native, asynchronous: true))
        );

        await using var joining = application.Another(tenant);
        await using var journal = joining.Adopting<JournalDatabase>(connection);
        await UseAsync(journal, native, asynchronous: true);
        Assert.Equal(tenant, await SettingAsync(connection, native));
        journal.Entries.Add(new JournalEntry { Partition = tenant, Text = tenant });
        await journal.SaveChangesAsync(Token);
        Assert.All(await journal.Entries.IgnoreQueryFilters().ToArrayAsync(Token), row =>
            Assert.Equal(tenant, row.Partition)
        );

        if (turn % 3 == 0)
            await transaction.CommitAsync(Token);
        else if (turn % 3 == 1)
            await transaction.RollbackAsync(Token);
        else
            await transaction.DisposeAsync();

        AssertRejected(await Record.ExceptionAsync(() => journal.Entries.CountAsync(Token)));
    }

    private static void AssertRejected(Exception? failure) =>
        Assert.IsAssignableFrom<InvalidOperationException>(failure);

    private static async Task UseAsync(DbContext joining, DbTransaction native, bool asynchronous)
    {
        if (asynchronous)
            await joining.Database.UseTransactionAsync(native, Token);
        else
            joining.Database.UseTransaction(native);
    }

    private static async Task<IDbContextTransaction> BeginAsync(DbContext owner, bool reused)
    {
        if (!reused)
            return await owner.Database.BeginTransactionAsync(Token);

        DbTransaction native;
        await using (var earlier = await owner.Database.BeginTransactionAsync(Token))
        {
            native = earlier.GetDbTransaction();
            await earlier.CommitAsync(Token);
        }

        var transaction = await owner.Database.BeginTransactionAsync(Token);
        Assert.Same(native, transaction.GetDbTransaction());
        return transaction;
    }

    // A transaction that no context began, with the owner's tenant in the setting.
    private static async Task<NpgsqlTransaction> BeginRawAsync(NpgsqlConnection connection)
    {
        var transaction = await connection.BeginTransactionAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT set_config(@setting, @value, true)",
            connection,
            transaction
        );
        command.Parameters.AddWithValue("setting", ProofDatabase.Setting);
        command.Parameters.AddWithValue("value", ProofDatabase.Alpha);
        await command.ExecuteScalarAsync(Token);
        return transaction;
    }

    private static async Task<string?> SettingAsync(
        NpgsqlConnection connection,
        DbTransaction transaction
    )
    {
        await using var command = new NpgsqlCommand(
            SettingSql,
            connection,
            (NpgsqlTransaction)transaction
        );
        return await command.ExecuteScalarAsync(Token) as string;
    }

    private static Task<long> CountAsync(ProofDatabase proof, string table) =>
        proof.AdminScalarAsync<long>($"SELECT count(*) FROM workspace.{table}", Token);

    private sealed class ReusedTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit() { }

        public override void Rollback() { }
    }
}
