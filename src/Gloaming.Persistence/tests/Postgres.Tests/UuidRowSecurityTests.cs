using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// uuid ownership (ADR 0041, G1) through the same transaction-local setup as RowSecurityTests.
public sealed class UuidRowSecurityTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private static readonly string Alpha = LedgerDatabase.Alpha.ToString("D");
    private static readonly string Beta = LedgerDatabase.Beta.ToString("D");
    private static readonly string[] AlphaAuditActions = ["Alpha", "Inserted"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BeginningTheTransactionEstablishesTheUuidTenantAndEndingItClearsItOnTheSameBackend()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        int? backend = null;
        foreach (string tenant in new[] { Alpha, Beta, Alpha })
        {
            await using var operation = new LedgerOperation(proof.Runtime, tenant);
            var database = operation.Database;
            await database.Database.OpenConnectionAsync(Token);
            await using (var transaction = await database.Database.BeginTransactionAsync(Token))
            {
                int current = await database
                    .Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"")
                    .SingleAsync(Token);
                if (backend is not null)
                    Assert.Equal(backend, current);

                backend = current;
                Assert.Equal(
                    Guid.Parse(tenant),
                    (await database.Entries.IgnoreQueryFilters().SingleAsync(Token)).Owner
                );
                Assert.Equal(Guid.Parse(tenant), (await database.Entries.SingleAsync(Token)).Owner);
                Assert.Equal(tenant, (await database.Audits.SingleAsync(Token)).TenantKey);
                if (tenant == Beta)
                    await transaction.RollbackAsync(Token);
                else
                    await transaction.CommitAsync(Token);
            }

            // Observe outside EF interception: the setting ended with the transaction, so both
            // policy shapes now deny every row and reject inserts on the same open connection.
            await using var inspect = new NpgsqlCommand(
                $"SELECT NULLIF(current_setting('{LedgerDatabase.Setting}', true), '')",
                (NpgsqlConnection)database.Database.GetDbConnection()
            );
            Assert.IsType<DBNull>(await inspect.ExecuteScalarAsync(Token));
            inspect.CommandText =
                "SELECT (SELECT count(*) FROM workspace.\"Ledger Entries\") + (SELECT count(*) FROM workspace.ledger_audit)";
            Assert.Equal(0L, await inspect.ExecuteScalarAsync(Token));
            inspect.CommandText =
                "INSERT INTO workspace.\"Ledger Entries\" (id, \"Owner\"\"Id\", body) VALUES (@id, @owner, 'Unbound')";
            inspect.Parameters.AddWithValue("id", Guid.NewGuid());
            inspect.Parameters.AddWithValue("owner", Guid.Parse(tenant));
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                inspect.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        }
    }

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

    [Fact]
    public async Task BulkAndRawSqlStayScopedAfterFiltersAreDisabled()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using (var operation = new LedgerOperation(proof.Runtime, Alpha))
        {
            var database = operation.Database;
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var entries = database.Entries.IgnoreQueryFilters();
            Assert.Equal(
                0,
                await entries
                    .Where(row => row.Id == LedgerDatabase.BetaEntryId)
                    .ExecuteUpdateAsync(
                        change => change.SetProperty(row => row.Body, "Foreign"),
                        Token
                    )
            );
            Assert.Equal(
                0,
                await entries
                    .Where(row => row.Id == LedgerDatabase.BetaEntryId)
                    .ExecuteDeleteAsync(Token)
            );
            Assert.Equal(
                0,
                await database.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE workspace.\"Ledger Entries\" SET body = 'Foreign' WHERE id = {LedgerDatabase.BetaEntryId}",
                    Token
                )
            );
            Assert.Equal(
                1,
                await entries.ExecuteUpdateAsync(
                    change => change.SetProperty(row => row.Body, "Changed"),
                    Token
                )
            );
            Assert.Equal(
                1,
                await database.Database.ExecuteSqlRawAsync(
                    "UPDATE workspace.ledger_audit SET action = 'Changed'",
                    Token
                )
            );
            Assert.Equal(1, await database.Audits.ExecuteDeleteAsync(Token));
            Assert.Equal(1, await entries.ExecuteDeleteAsync(Token));
            await transaction.CommitAsync(Token);
        }

        await using var beta = new LedgerOperation(proof.Runtime, Beta);
        await using var read = await beta.Database.Database.BeginTransactionAsync(Token);
        Assert.Equal("Beta", (await beta.Database.Entries.SingleAsync(Token)).Body);
        Assert.Equal("Beta", (await beta.Database.Audits.SingleAsync(Token)).Action);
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

    [Fact]
    public async Task UuidPolicyHelpersRoundTripWithoutCollation()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using (var admin = new NpgsqlConnection(proof.Admin))
        {
            await admin.OpenAsync(Token);
            await using var policies = new NpgsqlCommand(
                """
                SELECT c.relname, c.relrowsecurity AND c.relforcerowsecurity,
                    pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid)
                FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid
                WHERE p.polname = 'gloaming_tenant' ORDER BY c.relname
                """,
                admin
            );
            await using var reader = await policies.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal("Ledger Entries", reader.GetString(0));
            Assert.True(reader.GetBoolean(1));
            foreach (string expression in new[] { reader.GetString(2), reader.GetString(3) })
            {
                Assert.Contains("::uuid", expression, StringComparison.Ordinal);
                Assert.DoesNotContain("COLLATE", expression, StringComparison.Ordinal);
            }

            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal("ledger_audit", reader.GetString(0));
            Assert.Contains("COLLATE \"C\"", reader.GetString(2), StringComparison.Ordinal);
            Assert.False(await reader.ReadAsync(Token));
        }

        await proof.ApplyAsync(LedgerDatabase.Policies(false), Token);
        await using (var disabled = new LedgerOperation(proof.Runtime, Alpha))
        {
            await using var transaction = await disabled.Database.Database.BeginTransactionAsync(
                Token
            );
            Assert.Equal(2, await disabled.Database.Entries.IgnoreQueryFilters().CountAsync(Token));
            Assert.Equal(4, await disabled.Database.Audits.CountAsync(Token));
        }

        await proof.ApplyAsync(LedgerDatabase.Policies(true), Token);
        await using var enabled = new LedgerOperation(proof.Runtime, Alpha);
        await using var read = await enabled.Database.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await enabled.Database.Entries.IgnoreQueryFilters().CountAsync(Token));
        Assert.Equal(1, await enabled.Database.Audits.CountAsync(Token));
    }

    [Fact]
    public async Task ExistingOwnershipValidationStillRejectsForeignGuidOwners()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new LedgerOperation(proof.Runtime, Alpha);
        await using var transaction = await operation.Database.Database.BeginTransactionAsync(
            Token
        );
        operation.Database.Add(new LedgerEntry { Owner = LedgerDatabase.Beta, Body = "Forged" });
        var failure = await Assert.ThrowsAsync<TenantOwnershipException>(() =>
            operation.Database.SaveChangesAsync(Token)
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
    }
}
