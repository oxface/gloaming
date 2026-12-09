using System.Data.Common;
using System.Transactions;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// RlsAdoption.SameSettingAndTenant: a selected context joins, through UseTransaction, a native
// transaction that another selected context began on the shared connection.
public sealed class AdoptionTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private const string SettingSql = """
        SELECT NULLIF(current_setting('consumer.partition_key', true), '') AS "Value"
        """;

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

            // The adopted transaction ended with its owner; the guard no longer accepts it.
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

    [Theory]
    [InlineData("default", true)]
    [InlineData("unset", true)]
    [InlineData("empty", true)]
    [InlineData("empty", false)]
    [InlineData("tenant", true)]
    [InlineData("tenant", false)]
    [InlineData("setting", true)]
    [InlineData("unselected", true)]
    [InlineData("ambient", true)]
    public async Task OnlyATransactionCarryingTheAdoptingSettingForTheOperationTenantIsAdopted(
        string mode,
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var owner = new AdoptionOperation(
            proof,
            mode == "tenant" ? ProofDatabase.Beta : ProofDatabase.Alpha
        );
        await using var adopter =
            mode == "tenant" ? new AdoptionOperation(proof, ProofDatabase.Alpha) : null;
        var operation = adopter ?? owner;

        await owner.Notes.Database.OpenConnectionAsync(Token);
        var connection = (NpgsqlConnection)owner.Notes.Database.GetDbConnection();
        await using var plain = operation.Adopting<PlainDatabase>(connection);
        await using var begun = mode switch
        {
            "unset" => null,
            "unselected" => await plain.Database.BeginTransactionAsync(Token),
            _ => await owner.Notes.Database.BeginTransactionAsync(Token),
        };
        await using var unset = begun is null
            ? await connection.BeginTransactionAsync(Token)
            : null;
        var native = begun?.GetDbTransaction() ?? unset!;
        if (mode == "empty")
            await ExecuteAsync(
                $"SELECT set_config('{ProofDatabase.Setting}', '', true)",
                connection,
                native
            );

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
                if (mode is not ("default" or "ambient"))
                    Assert.Contains("operation tenant", failure.Message, StringComparison.Ordinal);
            }

            Assert.Null(adopting.Database.CurrentTransaction);
        }

        // The rejection leaves the transaction to its owner, still open and usable.
        Assert.Equal(1, await ExecuteAsync("SELECT 1", connection, native));
        await native.RollbackAsync(Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndedTransactionCannotAuthorizeCommandsOrAdoptionOnAnOpenConnection(
        bool commit
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(
            proof,
            ProofDatabase.Alpha,
            RlsScope.TransactionOrConnection
        );
        var notes = operation.Notes;
        await notes.Database.OpenConnectionAsync(Token);
        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        var connection = notes.Database.GetDbConnection();
        var native = transaction.GetDbTransaction();
        await using var journal = operation.Adopting<JournalDatabase>(connection);
        await journal.Database.UseTransactionAsync(native, Token);
        Assert.Equal(1, await journal.Entries.IgnoreQueryFilters().CountAsync(Token));
        if (commit)
            await transaction.CommitAsync(Token);
        else
            await transaction.RollbackAsync(Token);

        // The open session still has the same effective value, but the verified transaction ended.
        Assert.Equal(1, await notes.Notes.IgnoreQueryFilters().CountAsync(Token));
        var command = await Record.ExceptionAsync(() => journal.Entries.CountAsync(Token));
        await using var other = operation.Adopting<JournalDatabase>(connection);
        var adoption = await Record.ExceptionAsync(() =>
            other.Database.UseTransactionAsync(native, Token)
        );
        Assert.IsType<InvalidOperationException>(command);
        Assert.IsType<InvalidOperationException>(adoption);
        Assert.Null(other.Database.CurrentTransaction);
    }

    [Fact]
    public async Task CancelledAdoptionDoesNotPublishOrEndTheOwnerTransaction()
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
            await using (
                var setup = new NpgsqlCommand(
                    "SELECT set_config('consumer.partition_key', @tenant, true)",
                    connection,
                    native
                )
            )
            {
                setup.Parameters.AddWithValue("tenant", ProofDatabase.Alpha);
                await setup.ExecuteScalarAsync(Token);
            }

            await using var journal = operation.Adopting<JournalDatabase>(connection);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                journal.Database.UseTransactionAsync(native, Token)
            );
            Assert.Contains("reset-enabled", failure.Message, StringComparison.Ordinal);
            Assert.Null(journal.Database.CurrentTransaction);
            await native.RollbackAsync(Token);
        }
        finally
        {
            using var pool = new NpgsqlConnection(settings.ConnectionString);
            NpgsqlConnection.ClearPool(pool);
        }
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

    [Fact]
    public async Task TheCheckReadsTheEffectiveValueSoAConnectionScopeSessionTenantIsAdopted()
    {
        // Accepted in ADR 0041: a transaction without a local value, begun on a connection that
        // connection scope initialized for the same tenant, runs under that tenant throughout.
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(
            proof,
            ProofDatabase.Alpha,
            RlsScope.TransactionOrConnection
        );
        await operation.Notes.Database.OpenConnectionAsync(Token);
        var connection = (NpgsqlConnection)operation.Notes.Database.GetDbConnection();
        await using var native = await connection.BeginTransactionAsync(Token);
        await using var journal = operation.Adopting<JournalDatabase>(connection);
        await journal.Database.UseTransactionAsync(native, Token);
        Assert.Equal(
            ["Alpha"],
            await journal.Entries.IgnoreQueryFilters().Select(row => row.Text).ToArrayAsync(Token)
        );
        await native.RollbackAsync(Token);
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
