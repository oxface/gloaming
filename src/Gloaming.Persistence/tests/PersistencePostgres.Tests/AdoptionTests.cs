using System.Data.Common;
using System.Diagnostics;
using System.Transactions;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// RlsAdoption.SameSettingAndTenant: a selected context joins, through UseTransaction, the open
// transaction that another selected context in the same operation scope began on the shared
// connection, and only for that owner's observed lifetime.
public sealed class AdoptionTests(PostgreSqlFixture postgres)
{
    private const string SettingSql = """
        SELECT NULLIF(current_setting('consumer.partition_key', true), '') AS "Value"
        """;

    private const string Unobserved = "in this operation scope began";
    private const string Ended = "no longer its owner's open lifetime";
    private const string Unset = "must already carry";
    private const string CannotEnd = "can't commit or roll back the adopted RLS transaction";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task BothContextsWritesCommitOrRollBackTogetherUnderTheirPolicies(
        bool commit,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new AdoptionOperation(proof, ProofDatabase.Alpha))
        {
            var notes = operation.Notes;
            await using var transaction = asynchronous
                ? await notes.Database.BeginTransactionAsync(Token)
                : notes.Database.BeginTransaction();
            notes.Notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Decision" });
            await notes.SaveChangesAsync(Token);

            await using var journal = operation.Adopting<JournalDatabase>(
                notes.Database.GetDbConnection()
            );
            var native = transaction.GetDbTransaction();
            if (asynchronous)
                await journal.Database.UseTransactionAsync(native, Token);
            else
                journal.Database.UseTransaction(native);

            Assert.Same(native, journal.Database.CurrentTransaction?.GetDbTransaction());
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Joined" }
            );
            Assert.Equal(
                1,
                asynchronous ? await journal.SaveChangesAsync(Token) : journal.SaveChanges()
            );

            // Both contexts' commands run under the deployed policies: with EF filters off, each
            // sees only the tenant's rows, the seeded row and the write it just made.
            Assert.Equal(
                ["Alpha", "Decision"],
                await notes
                    .Notes.IgnoreQueryFilters()
                    .OrderBy(row => row.Body)
                    .Select(row => row.Body)
                    .ToArrayAsync(Token)
            );
            Assert.Equal(
                ["Alpha", "Joined"],
                await journal
                    .Entries.IgnoreQueryFilters()
                    .OrderBy(row => row.Text)
                    .Select(row => row.Text)
                    .ToArrayAsync(Token)
            );
            Assert.Equal(
                2,
                await journal
                    .Database.SqlQueryRaw<int>(
                        "SELECT count(*)::int AS \"Value\" FROM workspace.journal"
                    )
                    .SingleAsync(Token)
            );

            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);

            // The adopted transaction ended with its owner, which closed the connection it had
            // opened; EF drops the adopter's transaction when it reopens, and the guard rejects.
            var ended = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                journal.Entries.CountAsync(Token)
            );
            Assert.Contains("owning native", ended.Message, StringComparison.Ordinal);
        }

        Assert.Equal(
            commit ? 1L : 0L,
            await AdminCountAsync(proof, "\"Owned Notes\"", "body", "Decision")
        );
        Assert.Equal(commit ? 1L : 0L, await AdminCountAsync(proof, "journal", "text", "Joined"));
    }

    // Only the owner ends the transaction. An adopting context's commit or rollback would leave
    // the owner holding a native object that a later transaction can reuse, so both are rejected
    // and the owner's lifetime stays open for both contexts, also when the adopting context
    // passed UseTransaction the owner's own transaction id.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnAdoptingContextCannotCommitOrRollBackTheOwnersTransaction(
        bool asynchronous,
        bool ownerId
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new AdoptionOperation(proof, ProofDatabase.Alpha))
        {
            var notes = operation.Notes;
            await using var transaction = await notes.Database.BeginTransactionAsync(Token);
            await using var journal = operation.Adopting<JournalDatabase>(
                notes.Database.GetDbConnection()
            );
            await AdoptAsync(journal, transaction, asynchronous, ownerId);
            var adopted = journal.Database.CurrentTransaction!;
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Joined" }
            );
            await journal.SaveChangesAsync(Token);

            if (asynchronous)
            {
                AssertCannotEnd(await Record.ExceptionAsync(() => adopted.CommitAsync(Token)));
                AssertCannotEnd(await Record.ExceptionAsync(() => adopted.RollbackAsync(Token)));
            }
            else
            {
                AssertCannotEnd(Record.Exception(adopted.Commit));
                AssertCannotEnd(Record.Exception(adopted.Rollback));
            }

            Assert.Same(transaction, notes.Database.CurrentTransaction);
            Assert.Same(adopted, journal.Database.CurrentTransaction);
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "After" }
            );
            await journal.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(1L, await AdminCountAsync(proof, "journal", "text", "Joined"));
        Assert.Equal(1L, await AdminCountAsync(proof, "journal", "text", "After"));
    }

    // A context with UseRls but no selected entity performs no setup and doesn't opt in, so EF
    // lets it adopt the owner's transaction. Ending it would commit or roll back the owner's work
    // while the owner's lifetime stayed open on a native object that a later begin can reuse,
    // so commit and rollback are rejected before any SQL, also with the owner's transaction id
    // and when another operation scope's provider built the context, which can't see the
    // owner's scope. Disposing the adopted wrapper never ends a transaction the context didn't
    // begin. The owner then still commits or rolls back both contexts' writes together.
    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    public async Task AContextWithoutASettingCannotEndTheOwnersTransaction(
        bool commit,
        bool asynchronous,
        bool ownerId,
        bool otherScope
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new AdoptionOperation(proof, ProofDatabase.Alpha))
        await using (
            var other = otherScope ? new AdoptionOperation(proof, ProofDatabase.Alpha) : null
        )
        {
            var notes = operation.Notes;
            await using var transaction = await notes.Database.BeginTransactionAsync(Token);
            notes.Notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Decision" });
            await notes.SaveChangesAsync(Token);
            var native = transaction.GetDbTransaction();

            await using (
                var plain = (other ?? operation).Adopting<PlainDatabase>(native.Connection!)
            )
            {
                await AdoptAsync(plain, transaction, asynchronous, ownerId);
                var adopted = plain.Database.CurrentTransaction!;
                if (asynchronous)
                {
                    AssertCannotEnd(await Record.ExceptionAsync(() => adopted.CommitAsync(Token)));
                    AssertCannotEnd(
                        await Record.ExceptionAsync(() => adopted.RollbackAsync(Token))
                    );
                    await adopted.DisposeAsync();
                }
                else
                {
                    AssertCannotEnd(Record.Exception(adopted.Commit));
                    AssertCannotEnd(Record.Exception(adopted.Rollback));
                    adopted.Dispose();
                }
            }

            // The owner's lifetime is intact: a selected context still adopts it, and both
            // contexts' writes end with the owner.
            Assert.Same(transaction, notes.Database.CurrentTransaction);
            await using var journal = operation.Adopting<JournalDatabase>(native.Connection!);
            await journal.Database.UseTransactionAsync(native, Token);
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Joined" }
            );
            await journal.SaveChangesAsync(Token);
            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);
        }

        Assert.Equal(
            commit ? 1L : 0L,
            await AdminCountAsync(proof, "\"Owned Notes\"", "body", "Decision")
        );
        Assert.Equal(commit ? 1L : 0L, await AdminCountAsync(proof, "journal", "text", "Joined"));
    }

    // The rejection covers only an open lifetime of another context. A context without a
    // setting still commits and rolls back its own transactions: on another connection while
    // the owner's transaction is open, and on the owner's connection after the owner disposed
    // its transaction, when Npgsql reuses the native object that the ended lifetime recorded.
    // The same holds when another operation scope's provider built the context.
    [Theory]
    [InlineData("reused", true, true, false)]
    [InlineData("reused", true, false, false)]
    [InlineData("reused", false, true, false)]
    [InlineData("separate", true, true, false)]
    [InlineData("separate", false, false, false)]
    [InlineData("reused", true, false, true)]
    [InlineData("reused", false, true, true)]
    [InlineData("separate", true, true, true)]
    [InlineData("separate", false, false, true)]
    public async Task AContextWithoutASettingStillEndsItsOwnTransactions(
        string connection,
        bool commit,
        bool asynchronous,
        bool otherScope
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new AdoptionOperation(proof, ProofDatabase.Alpha))
        await using (
            var other = otherScope ? new AdoptionOperation(proof, ProofDatabase.Alpha) : null
        )
        {
            var notes = operation.Notes;
            await notes.Database.OpenConnectionAsync(Token);
            var owned = notes.Database.GetDbConnection();
            var transaction = await notes.Database.BeginTransactionAsync(Token);
            var ended = transaction.GetDbTransaction();
            if (connection == "reused")
                await transaction.DisposeAsync();

            // Runtime's pool holds one connection, which the owner keeps; this one is unpooled.
            await using var separate =
                connection == "separate"
                    ? new NpgsqlConnection(
                        new NpgsqlConnectionStringBuilder(proof.Runtime)
                        {
                            Pooling = false,
                        }.ConnectionString
                    )
                    : null;
            await using var plain = (other ?? operation).Adopting<PlainDatabase>(separate ?? owned);
            await using var own = asynchronous
                ? await plain.Database.BeginTransactionAsync(Token)
                : plain.Database.BeginTransaction();
            if (connection == "reused")
                Assert.Same(ended, own.GetDbTransaction());

            // The context has no selected entity, so it sets the tenant itself for this write.
            await plain.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_catalog.set_config({ProofDatabase.Setting}, {ProofDatabase.Alpha}, true)",
                Token
            );
            await plain.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO workspace.journal (id, partition_key, text) VALUES ({Guid.NewGuid()}, {ProofDatabase.Alpha}, 'Plain')",
                Token
            );
            if (commit && asynchronous)
                await own.CommitAsync(Token);
            else if (commit)
                own.Commit();
            else if (asynchronous)
                await own.RollbackAsync(Token);
            else
                own.Rollback();

            Assert.Null(plain.Database.CurrentTransaction);
            if (connection == "separate")
            {
                Assert.Same(transaction, notes.Database.CurrentTransaction);
                await transaction.CommitAsync(Token);
            }
        }

        Assert.Equal(commit ? 1L : 0L, await AdminCountAsync(proof, "journal", "text", "Plain"));
    }

    // Each mode produces a transaction that must not be adopted:
    // default: the adopting context did not opt in;
    // raw: the caller began it on the connection, so no owner initialized it;
    // session: like raw, but on a connection-scope session that already carries the tenant;
    // unselected: a context without an RLS selection began it, so no setup ran;
    // foreign: a selected owner began it in another operation scope, for another tenant;
    // setting: the adopting context uses a different setting name;
    // empty, tenant: the owner's transaction setting was cleared, or set to another tenant;
    // ambient: a System.Transactions scope is active.
    [Theory]
    [InlineData("default", true)]
    [InlineData("raw", true)]
    [InlineData("raw", false)]
    [InlineData("session", true)]
    [InlineData("unselected", true)]
    [InlineData("foreign", true)]
    [InlineData("foreign", false)]
    [InlineData("setting", true)]
    [InlineData("empty", true)]
    [InlineData("empty", false)]
    [InlineData("tenant", true)]
    [InlineData("tenant", false)]
    [InlineData("ambient", true)]
    public async Task OnlyAnOpenObservedTransactionForTheSettingAndTenantIsAdopted(
        string mode,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var owner = new AdoptionOperation(
            proof,
            mode == "foreign" ? ProofDatabase.Beta : ProofDatabase.Alpha,
            mode == "session" ? RlsScope.TransactionOrConnection : RlsScope.Transaction
        );
        await using var foreign =
            mode == "foreign" ? new AdoptionOperation(proof, ProofDatabase.Alpha) : null;
        var operation = foreign ?? owner;

        await owner.Notes.Database.OpenConnectionAsync(Token);
        var connection = (NpgsqlConnection)owner.Notes.Database.GetDbConnection();
        await using var plain = owner.Adopting<PlainDatabase>(connection);
        await using var begun = mode switch
        {
            "raw" or "session" => null,
            "unselected" => await plain.Database.BeginTransactionAsync(Token),
            _ => await owner.Notes.Database.BeginTransactionAsync(Token),
        };
        await using var unobserved = begun is null
            ? await connection.BeginTransactionAsync(Token)
            : null;
        var native = begun?.GetDbTransaction() ?? unobserved!;
        if (mode is "empty" or "tenant")
            await SetAsync(connection, native, mode == "empty" ? "" : ProofDatabase.Beta);

        // The session case carries the adopting tenant, so only the missing lifetime rejects it.
        if (mode == "session")
            Assert.Equal(ProofDatabase.Alpha, await SettingAsync(connection, native));

        DbContext adopting = mode switch
        {
            "default" => operation.Adopting<JournalDatabase>(connection, RlsAdoption.Reject),
            "setting" => operation.Adopting<LedgerDatabase>(connection),
            _ => operation.Adopting<JournalDatabase>(connection),
        };
        await using (adopting)
        {
            using (
                var ambient =
                    mode == "ambient"
                        ? new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)
                        : null
            )
            {
                var failure = await Record.ExceptionAsync(async () =>
                {
                    if (asynchronous)
                        await adopting.Database.UseTransactionAsync(native, Token);
                    else
                        adopting.Database.UseTransaction(native);
                });
                Assert.IsType<InvalidOperationException>(failure);
                string? expected = mode switch
                {
                    "default" => "RlsAdoption.SameSettingAndTenant",
                    "empty" or "tenant" => Unset,
                    "ambient" => null,
                    _ => Unobserved,
                };
                if (expected is not null)
                    Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
            }

            Assert.Null(adopting.Database.CurrentTransaction);
        }

        // The rejection leaves the transaction to its owner, still open and usable.
        Assert.Equal(1, await ExecuteAsync("SELECT 1", connection, native));
        await native.RollbackAsync(Token);
    }

    [Theory]
    [InlineData("commit", true)]
    [InlineData("commit", false)]
    [InlineData("rollback", true)]
    [InlineData("dispose", true)]
    [InlineData("dispose", false)]
    public async Task ATransactionItsOwnerEndedCannotBeAdopted(string end, bool asynchronous)
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha);
        var notes = operation.Notes;
        await notes.Database.OpenConnectionAsync(Token);
        var connection = notes.Database.GetDbConnection();
        var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        await EndAsync(transaction, end);

        await using var journal = operation.Adopting<JournalDatabase>(connection);
        var failure = await Record.ExceptionAsync(async () =>
        {
            if (asynchronous)
                await journal.Database.UseTransactionAsync(native, Token);
            else
                journal.Database.UseTransaction(native);
        });
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(Unobserved, failure.Message, StringComparison.Ordinal);
        Assert.Null(journal.Database.CurrentTransaction);
    }

    // The reuse case: Npgsql gives a new transaction on the same connection the same native
    // object, so a retained adopter's wrapper would otherwise reach the replacement. The guard
    // rejects saves, queries, savepoints, commit and rollback before any of them reach the server;
    // without a replacement, Npgsql itself already refuses a query on the completed object.
    // Connection scope is on, so even the raw replacement carries the operation tenant.
    [Theory]
    [InlineData("commit", "none", true)]
    [InlineData("commit", "owner", true)]
    [InlineData("commit", "owner", false)]
    [InlineData("commit", "raw", true)]
    [InlineData("rollback", "none", true)]
    [InlineData("rollback", "owner", true)]
    [InlineData("rollback", "raw", true)]
    [InlineData("dispose", "none", true)]
    [InlineData("dispose", "owner", true)]
    [InlineData("dispose", "raw", true)]
    [InlineData("dispose", "raw", false)]
    public async Task ARetainedAdopterIsRejectedOnceItsOwnerEndsEvenIfTheNativeObjectIsReused(
        string end,
        string replacement,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (
            var operation = new AdoptionOperation(
                proof,
                ProofDatabase.Alpha,
                RlsScope.TransactionOrConnection
            )
        )
        {
            var notes = operation.Notes;
            await notes.Database.OpenConnectionAsync(Token);
            var connection = (NpgsqlConnection)notes.Database.GetDbConnection();
            var transaction = await notes.Database.BeginTransactionAsync(Token);
            var native = transaction.GetDbTransaction();
            await using var journal = operation.Adopting<JournalDatabase>(connection);
            await journal.Database.UseTransactionAsync(native, Token);
            var adopted = journal.Database.CurrentTransaction!;
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Joined" }
            );
            await journal.SaveChangesAsync(Token);
            await EndAsync(transaction, end);

            var successor =
                replacement == "owner" ? await notes.Database.BeginTransactionAsync(Token) : null;
            var raw = replacement == "raw" ? await connection.BeginTransactionAsync(Token) : null;
            if (replacement != "none")
                Assert.Same(native, successor?.GetDbTransaction() ?? raw);

            Assert.Same(adopted, journal.Database.CurrentTransaction);
            Assert.Same(native, adopted.GetDbTransaction());
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Stale" }
            );
            var completed = replacement == "none";
            if (asynchronous)
            {
                AssertEnded(await Record.ExceptionAsync(() => journal.SaveChangesAsync(Token)));
                AssertEnded(
                    await Record.ExceptionAsync(() => journal.Entries.CountAsync(Token)),
                    completed
                );
                AssertEnded(
                    await Record.ExceptionAsync(() => adopted.CreateSavepointAsync("stale", Token))
                );
                AssertCannotEnd(await Record.ExceptionAsync(() => adopted.CommitAsync(Token)));
                AssertCannotEnd(await Record.ExceptionAsync(() => adopted.RollbackAsync(Token)));
            }
            else
            {
                AssertEnded(Record.Exception(() => journal.SaveChanges()));
                AssertEnded(Record.Exception(() => journal.Entries.Count()), completed);
                AssertEnded(Record.Exception(() => adopted.CreateSavepoint("stale")));
                AssertCannotEnd(Record.Exception(adopted.Commit));
                AssertCannotEnd(Record.Exception(adopted.Rollback));
            }

            // The rejected operations left any replacement open and unchanged for its owner.
            if (successor is not null)
            {
                // The successor is a new observed lifetime that a fresh adoption can join.
                await using var renewed = operation.Adopting<JournalDatabase>(connection);
                await renewed.Database.UseTransactionAsync(native, Token);
                renewed.Entries.Add(
                    new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Renewed" }
                );
                await renewed.SaveChangesAsync(Token);
                await successor.CommitAsync(Token);
            }

            if (raw is not null)
            {
                Assert.Equal(ProofDatabase.Alpha, await SettingAsync(connection, raw));
                await raw.CommitAsync(Token);
            }
        }

        Assert.Equal(
            end == "commit" ? 1L : 0L,
            await AdminCountAsync(proof, "journal", "text", "Joined")
        );
        Assert.Equal(0L, await AdminCountAsync(proof, "journal", "text", "Stale"));
        Assert.Equal(
            replacement == "owner" ? 1L : 0L,
            await AdminCountAsync(proof, "journal", "text", "Renewed")
        );
    }

    [Fact]
    public async Task CancellationBeforeTheAdoptionCheckDoesNotPublishOrEndTheOwnerTransaction()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha);
        var notes = operation.Notes;
        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        await using var journal = operation.Adopting<JournalDatabase>(
            notes.Database.GetDbConnection()
        );
        var native = transaction.GetDbTransaction();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            journal.Database.UseTransactionAsync(native, cancelled.Token)
        );
        Assert.Null(journal.Database.CurrentTransaction);
        Assert.Same(transaction, notes.Database.CurrentTransaction);
        Assert.Equal(1, await notes.Notes.IgnoreQueryFilters().CountAsync(Token));

        await journal.Database.UseTransactionAsync(native, Token);
        Assert.Equal(1, await journal.Entries.IgnoreQueryFilters().CountAsync(Token));
        await transaction.RollbackAsync(Token);
    }

    [Fact]
    public async Task CancellationDuringTheAdoptionCheckDoesNotPublishOrEndTheOwnerTransaction()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha);
        var notes = operation.Notes;
        await notes.Database.OpenConnectionAsync(Token);
        var connection = (NpgsqlConnection)notes.Database.GetDbConnection();
        var transaction = await notes.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        await using var journal = operation.Adopting<JournalDatabase>(connection);

        // Every name in the adoption check is schema-qualified, so nothing on the search path
        // can hold it. The admin instead locks pg_collation, which this backend reads on its
        // first lookup of pg_catalog."C", so the check waits on the server while the
        // cancellation arrives.
        await using var admin = new NpgsqlConnection(proof.Admin);
        await admin.OpenAsync(Token);
        await using var hold = await admin.BeginTransactionAsync(Token);
        await ExecuteAsync(
            "LOCK TABLE pg_catalog.pg_collation IN ACCESS EXCLUSIVE MODE",
            admin,
            hold
        );

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var elapsed = Stopwatch.StartNew();
        var adoption = journal.Database.UseTransactionAsync(native, cancellation.Token);
        await WaitingAsync(proof, connection.ProcessID, "Lock");
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adoption);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(20), "The check was not interrupted.");
        await hold.RollbackAsync(Token);

        Assert.Null(journal.Database.CurrentTransaction);
        Assert.Same(transaction, notes.Database.CurrentTransaction);

        // The cancelled statement aborted the transaction on the server. Its owner still holds
        // it and rolls it back; no adoption was recorded, and the next lifetime adopts normally.
        var aborted = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync("SELECT 1", connection, native)
        );
        Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, aborted.SqlState);
        await transaction.RollbackAsync(Token);
        await transaction.DisposeAsync();

        await using var next = await notes.Database.BeginTransactionAsync(Token);
        await journal.Database.UseTransactionAsync(next.GetDbTransaction(), Token);
        Assert.Equal(1, await journal.Entries.IgnoreQueryFilters().CountAsync(Token));
        await next.RollbackAsync(Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASavepointRollbackInTheAdoptingContextKeepsTheTenant(bool asynchronous)
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new AdoptionOperation(proof, ProofDatabase.Alpha))
        {
            var notes = operation.Notes;
            await using var transaction = await notes.Database.BeginTransactionAsync(Token);
            await using var journal = operation.Adopting<JournalDatabase>(
                notes.Database.GetDbConnection()
            );
            await journal.Database.UseTransactionAsync(transaction.GetDbTransaction(), Token);
            var adopted = journal.Database.CurrentTransaction!;
            if (asynchronous)
                await adopted.CreateSavepointAsync("adopted", Token);
            else
                adopted.CreateSavepoint("adopted");

            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Discarded" }
            );
            await journal.SaveChangesAsync(Token);

            // WITH CHECK rejects a foreign row from the adopting context, aborting the transaction
            // until the savepoint rollback.
            var foreign = await Assert.ThrowsAsync<PostgresException>(() =>
                journal.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO workspace.journal (id, partition_key, text) VALUES ({Guid.NewGuid()}, {ProofDatabase.Beta}, 'Forged')",
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, foreign.SqlState);

            if (asynchronous)
                await adopted.RollbackToSavepointAsync("adopted", Token);
            else
                adopted.RollbackToSavepoint("adopted");

            journal.ChangeTracker.Clear();
            Assert.Equal(
                ProofDatabase.Alpha,
                await journal.Database.SqlQueryRaw<string>(SettingSql).SingleAsync(Token)
            );
            Assert.Equal(
                ["Alpha"],
                await journal
                    .Entries.IgnoreQueryFilters()
                    .Select(row => row.Text)
                    .ToArrayAsync(Token)
            );
            journal.Entries.Add(
                new JournalEntry { Partition = ProofDatabase.Alpha, Text = "Kept" }
            );
            await journal.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(0L, await AdminCountAsync(proof, "journal", "text", "Discarded"));
        Assert.Equal(1L, await AdminCountAsync(proof, "journal", "text", "Kept"));
    }

    // An owner can't begin on an unsafe pool mode (setup rejects it), so a matching value set by
    // the caller is never an observed lifetime; RequireResetOnClose stays as a second check.
    [Theory]
    [InlineData("reset")]
    [InlineData("multiplex")]
    public async Task UnsafePoolModesStayRejectedEvenWhenTheValueMatches(string mode)
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        var settings = new NpgsqlConnectionStringBuilder(proof.Runtime)
        {
            NoResetOnClose = mode == "reset",
            Multiplexing = mode == "multiplex",
        };
        try
        {
            await using var operation = new AdoptionOperation(proof, ProofDatabase.Alpha);
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(Token);
            await using var native = await connection.BeginTransactionAsync(Token);
            await SetAsync(connection, native, ProofDatabase.Alpha);

            await using var journal = operation.Adopting<JournalDatabase>(connection);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                journal.Database.UseTransactionAsync(native, Token)
            );
            Assert.Contains(Unobserved, failure.Message, StringComparison.Ordinal);
            Assert.Null(journal.Database.CurrentTransaction);
            await native.RollbackAsync(Token);
        }
        finally
        {
            using var pool = new NpgsqlConnection(settings.ConnectionString);
            NpgsqlConnection.ClearPool(pool);
        }
    }

    [Fact]
    public void OneDbContextTypeUsesOneAdoptionPerOperationScope()
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantContextAccessor, TenantContextAccessor>();
        services.AddPostgresTenantRowSecurity<JournalDatabase>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        new DbContextOptionsBuilder<JournalDatabase>().UseRls<JournalDatabase>(
            scope.ServiceProvider,
            adoption: RlsAdoption.SameSettingAndTenant
        );
        Assert.Throws<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<JournalDatabase>().UseRls<JournalDatabase>(
                scope.ServiceProvider
            )
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DbContextOptionsBuilder<JournalDatabase>().UseRls<JournalDatabase>(
                scope.ServiceProvider,
                adoption: (RlsAdoption)0
            )
        );
    }

    private static void AssertCannotEnd(Exception? failure)
    {
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(CannotEnd, failure.Message, StringComparison.Ordinal);
    }

    // Without a replacement, Npgsql itself refuses to attach the completed native transaction to
    // a new command, before EF's command interceptors run; either way no SQL is sent.
    private static void AssertEnded(Exception? failure, bool completed = false)
    {
        Assert.IsType<InvalidOperationException>(failure);
        if (!completed || failure.Message != "Transaction is already completed")
            Assert.Contains(Ended, failure.Message, StringComparison.Ordinal);
    }

    // Adopts the owner's transaction through EF, optionally under the owner's own transaction id.
    private static async Task AdoptAsync(
        DbContext adopting,
        IDbContextTransaction owner,
        bool asynchronous,
        bool ownerId
    )
    {
        var native = owner.GetDbTransaction();
        if (asynchronous && ownerId)
            await adopting.Database.UseTransactionAsync(native, owner.TransactionId, Token);
        else if (asynchronous)
            await adopting.Database.UseTransactionAsync(native, Token);
        else if (ownerId)
            adopting.Database.UseTransaction(native, owner.TransactionId);
        else
            adopting.Database.UseTransaction(native);

        Assert.Equal(
            ownerId,
            adopting.Database.CurrentTransaction!.TransactionId == owner.TransactionId
        );
    }

    private static async Task EndAsync(IDbContextTransaction transaction, string end)
    {
        switch (end)
        {
            case "commit":
                await transaction.CommitAsync(Token);
                break;
            case "rollback":
                await transaction.RollbackAsync(Token);
                break;
            default:
                await transaction.DisposeAsync();
                break;
        }
    }

    // Waits until the connection's backend waits for the given event type, as seen from the
    // postgres database, so a lock held on the proof database's catalogs can't block the poll.
    private static async Task WaitingAsync(ProofDatabase proof, int backend, string eventType)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(proof.Admin)
            {
                Database = "postgres",
            }.ConnectionString
        );
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE pid = @pid AND wait_event_type = @type",
            connection
        );
        command.Parameters.AddWithValue("pid", backend);
        command.Parameters.AddWithValue("type", eventType);
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(10); )
        {
            if ((long)(await command.ExecuteScalarAsync(Token))! == 1)
                return;

            await Task.Delay(50, Token);
        }

        Assert.Fail($"The adoption check did not wait for {eventType}.");
    }

    private static async Task SetAsync(
        NpgsqlConnection connection,
        DbTransaction transaction,
        string value
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config(@setting, @value, true)",
            connection,
            (NpgsqlTransaction)transaction
        );
        command.Parameters.AddWithValue("setting", ProofDatabase.Setting);
        command.Parameters.AddWithValue("value", value);
        await command.ExecuteScalarAsync(Token);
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

    private static async Task<int> ExecuteAsync(
        string sql,
        NpgsqlConnection connection,
        DbTransaction transaction
    )
    {
        await using var command = new NpgsqlCommand(
            sql,
            connection,
            (NpgsqlTransaction)transaction
        );
        return await command.ExecuteScalarAsync(Token) is int value ? value : 0;
    }

    private static async Task<long> AdminCountAsync(
        ProofDatabase proof,
        string table,
        string column,
        string value
    )
    {
        await using var connection = new NpgsqlConnection(proof.Admin);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM workspace.{table} WHERE {column} = @value",
            connection
        );
        command.Parameters.AddWithValue("value", value);
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }
}
