using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// uuid ownership (ADR 0041) through the same transaction-local setup as RowSecurityTests, which
// owns the begin/clear, bulk and raw-SQL proofs. These cover what the uuid policy changes: its
// WITH CHECK, one setting over uuid and text tables, and a tenant that isn't a Guid.
public sealed class UuidRowSecurityTests(PostgreSqlFixture postgres)
{
    private static readonly string Alpha = LedgerDatabase.Alpha.ToString("D");
    private static readonly string Beta = LedgerDatabase.Beta.ToString("D");
    private static readonly string[] AlphaAuditActions = ["Alpha", "Inserted"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneSettingServesUuidOwnedAndTextPolicyTablesInOneContext(bool asynchronous)
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        var entryId = Guid.NewGuid();
        await using (var alpha = new LedgerOperation(proof.Runtime, Alpha))
        {
            var database = alpha.Database;
            await using var transaction = asynchronous
                ? await database.Database.BeginTransactionAsync(Token)
                : database.Database.BeginTransaction();
            var entry = new LedgerEntry
            {
                Id = entryId,
                Owner = LedgerDatabase.Alpha,
                Body = "Inserted",
            };
            database.Entries.Add(entry);
            database.Audits.Add(new LedgerAudit { TenantKey = Alpha, Action = "Inserted" });
            Assert.Equal(
                2,
                asynchronous ? await database.SaveChangesAsync(Token) : database.SaveChanges()
            );
            entry.Body = "Updated";
            Assert.Equal(
                1,
                asynchronous ? await database.SaveChangesAsync(Token) : database.SaveChanges()
            );
            // The uppercase spelling of Alpha is the same uuid but a different text key.
            Assert.Equal(
                AlphaAuditActions,
                await database
                    .Audits.OrderBy(row => row.Action)
                    .Select(row => row.Action)
                    .ToArrayAsync(Token)
            );
            if (asynchronous)
                await transaction.CommitAsync(Token);
            else
                transaction.Commit();
        }

        await using var beta = new LedgerOperation(proof.Runtime, Beta);
        await using var read = await beta.Database.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            LedgerDatabase.BetaEntryId,
            (await beta.Database.Entries.SingleAsync(Token)).Id
        );
        Assert.Equal("Beta", (await beta.Database.Audits.SingleAsync(Token)).Action);
        Assert.False(
            await beta
                .Database.Entries.IgnoreQueryFilters()
                .AnyAsync(row => row.Id == entryId, Token)
        );
    }

    [Fact]
    public async Task WithCheckRejectsForeignTrackedAndRawInsertsAndOwnershipChanges()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using (var faulty = new LedgerOperation(proof.Runtime, Alpha, validateWrites: false))
        {
            await using var transaction = await faulty.Database.Database.BeginTransactionAsync(
                Token
            );
            faulty.Database.Add(new LedgerEntry { Owner = LedgerDatabase.Beta, Body = "Forged" });
            var tracked = await Assert.ThrowsAsync<DbUpdateException>(() =>
                faulty.Database.SaveChangesAsync(Token)
            );
            Assert.Equal(
                PostgresErrorCodes.InsufficientPrivilege,
                Assert.IsType<PostgresException>(tracked.InnerException).SqlState
            );
        }

        await using var operation = new LedgerOperation(proof.Runtime, Alpha);
        var database = operation.Database;
        await using var write = await database.Database.BeginTransactionAsync(Token);
        foreach (
            FormattableString forged in new FormattableString[]
            {
                $"INSERT INTO workspace.\"Ledger Entries\" (id, \"Owner\"\"Id\", body) VALUES ({Guid.NewGuid()}, {LedgerDatabase.Beta}, 'Forged')",
                $"UPDATE workspace.\"Ledger Entries\" SET \"Owner\"\"Id\" = {LedgerDatabase.Beta}",
                $"INSERT INTO workspace.ledger_audit (id, tenant_key, action) VALUES ({Guid.NewGuid()}, {Alpha.ToUpperInvariant()}, 'Forged')",
                $"INSERT INTO workspace.ledger_audit (id, tenant_key, action) VALUES ({Guid.NewGuid()}, NULL, 'Forged')",
                $"UPDATE workspace.ledger_audit SET tenant_key = {Beta}",
            }
        )
        {
            await write.CreateSavepointAsync("before_forgery", Token);
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                database.Database.ExecuteSqlInterpolatedAsync(forged, Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
            await write.RollbackToSavepointAsync("before_forgery", Token);
        }

        await write.CreateSavepointAsync("before_bulk_transfer", Token);
        var transfer = await Assert.ThrowsAsync<PostgresException>(() =>
            database
                .Entries.IgnoreQueryFilters()
                .ExecuteUpdateAsync(
                    change => change.SetProperty(row => row.Owner, LedgerDatabase.Beta),
                    Token
                )
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, transfer.SqlState);
        await write.RollbackToSavepointAsync("before_bulk_transfer", Token);
        Assert.Equal(LedgerDatabase.Alpha, (await database.Entries.SingleAsync(Token)).Owner);
        await write.CommitAsync(Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANonGuidTenantFailsClosedOnTheFirstUuidProtectedStatement(bool write)
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new LedgerOperation(proof.Runtime, "not-a-guid"))
        {
            // Setup accepts the opaque tenant; the uuid policy's cast is what rejects it.
            var database = operation.Database;
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var failure = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                if (write)
                    await database.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO workspace.\"Ledger Entries\" (id, \"Owner\"\"Id\", body) VALUES ({Guid.NewGuid()}, {LedgerDatabase.Alpha}, 'Written')",
                        Token
                    );
                else
                    await database.Entries.IgnoreQueryFilters().ToListAsync(Token);
            });
            Assert.Equal(PostgresErrorCodes.InvalidTextRepresentation, failure.SqlState);
            // The transaction is aborted: even the text-policy table can no longer be read.
            var aborted = await Assert.ThrowsAsync<PostgresException>(() =>
                database.Audits.ToListAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, aborted.SqlState);
        }

        await using var admin = new NpgsqlConnection(proof.Admin);
        await admin.OpenAsync(Token);
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM workspace.\"Ledger Entries\"",
            admin
        );
        Assert.Equal(2L, await count.ExecuteScalarAsync(Token));
    }
}
