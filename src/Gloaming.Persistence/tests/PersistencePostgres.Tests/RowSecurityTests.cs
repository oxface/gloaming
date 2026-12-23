using System.Data;
using System.Data.Common;
using System.Transactions;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

public sealed class RowSecurityTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TenantSetting_AcrossTransactionsOnOneBackend_LastsOnlyForItsTransaction()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        int? backend = null;
        Microsoft.EntityFrameworkCore.Metadata.IModel? model = null;
        foreach (
            string partition in new[]
            {
                ProofDatabase.Alpha,
                ProofDatabase.Beta,
                ProofDatabase.Alpha,
            }
        )
        {
            await using var operation = new Operation(proof.Runtime, partition);
            var database = operation.Database;
            if (model is not null)
                Assert.Same(model, database.Model);

            model = database.Model;
            var context = operation.Tenancy.Current;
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
                    partition,
                    (await database.Notes.IgnoreQueryFilters().SingleAsync(Token)).Partition
                );
                Assert.Equal(partition, (await database.Notes.SingleAsync(Token)).Partition);
                Assert.Same(context, operation.Tenancy.Current);
                if (partition == ProofDatabase.Beta)
                    await transaction.RollbackAsync(Token);
                else
                    await transaction.CommitAsync(Token);
            }

            // Observe outside EF interception: commit/rollback cleared local context even
            // though this logical connection is still open and the physical backend is unchanged.
            await using var inspect = new NpgsqlCommand(
                "SELECT NULLIF(current_setting('consumer.partition_key', true), '')",
                (NpgsqlConnection)database.Database.GetDbConnection()
            );
            Assert.IsType<DBNull>(await inspect.ExecuteScalarAsync(Token));
            inspect.CommandText = "SELECT count(*) FROM workspace.\"Owned Notes\"";
            Assert.Equal(0L, await inspect.ExecuteScalarAsync(Token));
            inspect.CommandText =
                "INSERT INTO workspace.\"Owned Notes\" (id, \"Partition\"\"Key\", body) VALUES (@id, @owner, 'Unbound')";
            inspect.Parameters.AddWithValue("id", Guid.NewGuid());
            inspect.Parameters.AddWithValue("owner", partition);
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                inspect.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        }
    }

    // The operations of two tenants stay open side by side and take turns on one backend, as
    // requests on a pool do. Every turn reads and writes past the EF filter and without the save
    // guard, so only the tenant setting and the policy keep the rows apart.
    [Theory]
    [InlineData(RlsScope.Transaction)]
    [InlineData(RlsScope.TransactionOrConnection)]
    public async Task InterleavedOperations_OfTwoTenantsOnOnePool_ReadAndWriteOnlyTheirOwnRows(
        RlsScope scope
    )
    {
        const int Turns = 3;
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var alpha = new Operation(
            proof.Runtime,
            ProofDatabase.Alpha,
            validateWrites: false,
            scope: scope
        );
        await using var beta = new Operation(
            proof.Runtime,
            ProofDatabase.Beta,
            validateWrites: false,
            scope: scope
        );
        var backends = new HashSet<int>();
        for (int turn = 1; turn <= Turns; turn++)
        {
            foreach (
                var (operation, partition) in new[]
                {
                    (alpha, ProofDatabase.Alpha),
                    (beta, ProofDatabase.Beta),
                }
            )
            {
                var database = operation.Database;
                var rows = database.Notes.IgnoreQueryFilters();

                // Connection scope reads and updates in bulk without a transaction.
                await using (
                    var transaction =
                        scope == RlsScope.Transaction
                            ? await database.Database.BeginTransactionAsync(Token)
                            : null
                )
                {
                    backends.Add(
                        await database
                            .Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"")
                            .SingleAsync(Token)
                    );
                    Assert.Equal(
                        Enumerable.Repeat(partition, turn),
                        await rows.Select(row => row.Partition).ToArrayAsync(Token)
                    );
                    Assert.Equal(
                        turn,
                        await rows.ExecuteUpdateAsync(
                            change => change.SetProperty(row => row.Body, $"{partition} {turn}"),
                            Token
                        )
                    );
                    if (transaction is not null)
                        await transaction.CommitAsync(Token);
                }

                await using var save = await database.Database.BeginTransactionAsync(Token);
                database.Notes.Add(new Note { Partition = partition, Body = "Added" });
                await database.SaveChangesAsync(Token);
                await save.CommitAsync(Token);
            }
        }

        Assert.Single(backends);
        Assert.Equal(
            $"""
            {ProofDatabase.Beta}/Added/1
            {ProofDatabase.Beta}/{ProofDatabase.Beta} {Turns}/{Turns}
            {ProofDatabase.Alpha}/Added/1
            {ProofDatabase.Alpha}/{ProofDatabase.Alpha} {Turns}/{Turns}
            """.ReplaceLineEndings("\n"),
            await proof.AdminScalarAsync<string>(
                """
                SELECT string_agg(concat_ws('/', "Partition""Key", body, rows), E'\n'
                    ORDER BY "Partition""Key" COLLATE "C", body COLLATE "C")
                FROM (
                    SELECT "Partition""Key", body, count(*) AS rows
                    FROM workspace."Owned Notes" GROUP BY 1, 2
                ) AS notes
                """,
                Token
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackedWrites_InATransactionUnderRls_AffectOneRowEachAndReturnTheGeneratedRevision(
        bool asynchronous
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        var database = operation.Database;
        await using var transaction = asynchronous
            ? await database.Database.BeginTransactionAsync(Token)
            : database.Database.BeginTransaction();
        var added = new Note { Partition = ProofDatabase.Alpha, Body = "Inserted" };
        database.Notes.Add(added);
        Assert.Equal(
            1,
            asynchronous ? await database.SaveChangesAsync(Token) : database.SaveChanges()
        );
        Assert.Equal(10, added.Revision);
        added.Body = "Updated";
        Assert.Equal(
            1,
            asynchronous ? await database.SaveChangesAsync(Token) : database.SaveChanges()
        );
        database.Remove(added);
        Assert.Equal(
            1,
            asynchronous ? await database.SaveChangesAsync(Token) : database.SaveChanges()
        );
        Assert.Equal(
            1,
            asynchronous
                ? await database.Notes.IgnoreQueryFilters().CountAsync(Token)
                : database.Notes.IgnoreQueryFilters().Count()
        );
        if (asynchronous)
            await transaction.CommitAsync(Token);
        else
            transaction.Commit();
    }

    [Fact]
    public async Task ForeignTrackedInsert_WithoutTheSaveGuard_IsRejectedByThePolicy()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(
            proof.Runtime,
            ProofDatabase.Alpha,
            validateWrites: false
        );
        await using var transaction = await operation.Database.Database.BeginTransactionAsync(
            Token
        );
        operation.Database.Add(new Note { Partition = ProofDatabase.Beta, Body = "Forged" });
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            operation.Database.SaveChangesAsync(Token)
        );
        Assert.Equal(
            PostgresErrorCodes.InsufficientPrivilege,
            Assert.IsType<PostgresException>(failure.InnerException).SqlState
        );
    }

    [Fact]
    public async Task BulkAndRawWrites_WithQueryFiltersDisabled_AreLimitedByThePolicy()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using (var operation = new Operation(proof.Runtime, ProofDatabase.Alpha))
        {
            var database = operation.Database;
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                0,
                await database
                    .Notes.IgnoreQueryFilters()
                    .Where(row => row.Id == proof.BetaId)
                    .ExecuteUpdateAsync(
                        change => change.SetProperty(row => row.Body, "Foreign"),
                        Token
                    )
            );
            Assert.Equal(
                0,
                await database
                    .Notes.IgnoreQueryFilters()
                    .Where(row => row.Id == proof.BetaId)
                    .ExecuteDeleteAsync(Token)
            );
            Assert.Equal(
                1,
                await database
                    .Notes.IgnoreQueryFilters()
                    .ExecuteUpdateAsync(
                        change => change.SetProperty(row => row.Body, "Changed"),
                        Token
                    )
            );
            await transaction.CreateSavepointAsync("before_bad_update", Token);
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                database
                    .Notes.IgnoreQueryFilters()
                    .ExecuteUpdateAsync(
                        change => change.SetProperty(row => row.Partition, ProofDatabase.Beta),
                        Token
                    )
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
            await transaction.RollbackToSavepointAsync("before_bad_update", Token);
            await transaction.CreateSavepointAsync("before_bad_insert", Token);
            failure = await Assert.ThrowsAsync<PostgresException>(() =>
                database.Database.ExecuteSqlAsync(
                    $"INSERT INTO workspace.\"Owned Notes\" (id, \"Partition\"\"Key\", body) VALUES ({Guid.NewGuid()}, {ProofDatabase.Beta}, 'Forged')",
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
            await transaction.RollbackToSavepointAsync("before_bad_insert", Token);
            Assert.Equal(
                0,
                await database.Database.ExecuteSqlAsync(
                    $"UPDATE workspace.\"Owned Notes\" SET body = 'Foreign' WHERE id = {proof.BetaId}",
                    Token
                )
            );
            Assert.Equal(1, await database.Notes.IgnoreQueryFilters().ExecuteDeleteAsync(Token));
            await transaction.CommitAsync(Token);
        }

        await using var beta = new Operation(proof.Runtime, ProofDatabase.Beta);
        await using var read = await beta.Database.Database.BeginTransactionAsync(Token);
        Assert.Equal("Beta", (await beta.Database.Notes.SingleAsync(Token)).Body);
    }

    [Fact]
    public async Task OperationTenant_AfterSavepointRollbackAndInNewTransactions_IsUnchanged()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        var database = operation.Database;
        await database.Database.OpenConnectionAsync(Token);
        await using (var transaction = await database.Database.BeginTransactionAsync(Token))
        {
            Assert.Same(transaction, database.Database.CurrentTransaction);
            await transaction.CreateSavepointAsync("before_work", Token);
            Assert.Equal(
                1,
                await database.Notes.ExecuteUpdateAsync(
                    change => change.SetProperty(row => row.Body, "Uncommitted"),
                    Token
                )
            );
            await transaction.RollbackToSavepointAsync("before_work", Token);
            Assert.Equal(
                "Alpha",
                (await database.Notes.AsNoTracking().IgnoreQueryFilters().SingleAsync(Token)).Body
            );
            await transaction.RollbackAsync(Token);
        }

        await using var next = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await database.Notes.IgnoreQueryFilters().CountAsync(Token));
        await database.Notes.ExecuteUpdateAsync(
            change => change.SetProperty(row => row.Body, "Committed"),
            Token
        );
        await next.CommitAsync(Token);
        await using var read = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            "Committed",
            (await database.Notes.AsNoTracking().IgnoreQueryFilters().SingleAsync(Token)).Body
        );
    }

    [Theory]
    [InlineData("read")]
    [InlineData("save")]
    [InlineData("bulk")]
    [InlineData("raw")]
    public async Task ProtectedWork_WithoutACallerTransaction_IsRejected(string path)
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        var database = operation.Database;
        if (path == "save")
            database.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Not saved" });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (path == "save")
                await database.SaveChangesAsync(Token);
            else if (path == "bulk")
                await database.Notes.IgnoreQueryFilters().ExecuteDeleteAsync(Token);
            else if (path == "raw")
                await database.Database.ExecuteSqlRawAsync(
                    "DELETE FROM workspace.\"Owned Notes\"",
                    Token
                );
            else
                await database.Notes.IgnoreQueryFilters().CountAsync(Token);
        });
        Assert.Contains("transaction", failure.Message, StringComparison.Ordinal);
        Assert.Null(database.Database.CurrentTransaction);
    }

    [Fact]
    public async Task ProtectedCommand_AfterTheOperationScopeIsDisposed_IsRejectedAsDisposed()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        // The caller constructed this context, so disposing the scope leaves it usable.
        await using var database = new ConsumerDatabase(
            (DbContextOptions<ConsumerDatabase>)operation.Database.GetService<IDbContextOptions>(),
            operation.Tenancy
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await operation.DisposeAsync();

        var read = await Record.ExceptionAsync(() =>
            database.Notes.IgnoreQueryFilters().SingleAsync(Token)
        );
        var write = await Record.ExceptionAsync(() =>
            database.Database.ExecuteSqlRawAsync(
                "UPDATE workspace.\"Owned Notes\" SET body = 'Changed'",
                Token
            )
        );
        // Commits natively, past the interceptor, so a write that ran would be visible.
        await transaction.GetDbTransaction().CommitAsync(Token);

        Assert.Equal(
            "Alpha",
            await proof.AdminScalarAsync<string>(
                $"SELECT body FROM workspace.\"Owned Notes\" WHERE id = '{proof.AlphaId}'",
                Token
            )
        );
        Assert.IsType<ObjectDisposedException>(read);
        Assert.IsType<ObjectDisposedException>(write);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tenantless")]
    public async Task Transaction_WithoutAnOperationTenant_IsRejectedAndNotLeftOpen(
        string? selected
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, selected);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            operation.Database.Database.BeginTransactionAsync(Token)
        );
        Assert.Null(operation.Database.Database.CurrentTransaction);
        // The failed BeginTransaction did not leave a native transaction behind.
        await using var native = await (
            (NpgsqlConnection)operation.Database.Database.GetDbConnection()
        ).BeginTransactionAsync(Token);
        await native.RollbackAsync(Token);
    }

    [Fact]
    public async Task TenantlessSave_WithoutATransaction_IsRejectedForTheMissingTenant()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(
            proof.Runtime,
            "tenantless",
            validateWrites: false
        );
        operation.Database.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Not saved" });

        await Assert.ThrowsAsync<TenantRequiredException>(() =>
            operation.Database.SaveChangesAsync(Token)
        );
    }

    // Options built by hand without UseRls set no tenant and run no guard, so PostgreSQL alone hides
    // every row and refuses the insert. Without the registration, reads on the options EF's DI builds
    // see no row either, the save coordinator refuses the save, and UseRls itself fails.
    [Fact]
    public async Task RlsSetup_WithoutUseRlsOrItsRegistration_FailsClosed()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        using var tenancy = new TenantContextAccessor();
        tenancy.Initialize(TenantContext.ForTenant(new(ProofDatabase.Alpha)));
        await using (
            var database = new ConsumerDatabase(
                new DbContextOptionsBuilder<ConsumerDatabase>().UseNpgsql(proof.Runtime).Options,
                tenancy
            )
        )
        {
            var notes = database.Notes;
            Assert.Equal(0, await notes.CountAsync(Token));
            Assert.Equal(0, await notes.IgnoreQueryFilters().CountAsync(Token));
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(0, await notes.CountAsync(Token));
            Assert.Equal(0, await notes.IgnoreQueryFilters().CountAsync(Token));
            notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Not saved" });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                database.SaveChangesAsync(Token)
            );
            Assert.Equal(
                PostgresErrorCodes.InsufficientPrivilege,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
        }

        await using (
            var operation = new Operation(proof.Runtime, ProofDatabase.Alpha, registerRls: false)
        )
        {
            var notes = operation.Database.Notes;
            Assert.Equal(0, await notes.IgnoreQueryFilters().CountAsync(Token));
            notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Not saved" });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                operation.Database.SaveChangesAsync(Token)
            );
        }

        using var provider = new ServiceCollection().BuildServiceProvider();
        var options = new DbContextOptionsBuilder<ConsumerDatabase>().UseNpgsql(proof.Runtime);
        Assert.Throws<InvalidOperationException>(() => options.UseRls<ConsumerDatabase>(provider));
    }

    [Fact]
    public async Task TransactionSetup_WhenCancelled_DisposesTheTransactionAndAllowsAFreshRetry()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var hook = new CancelAfterStarting(cancelled);
        await using (
            var operation = new Operation(proof.Runtime, ProofDatabase.Alpha, configure: options =>
                options.AddInterceptors(hook)
            )
        )
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                operation.Database.Database.BeginTransactionAsync(cancelled.Token)
            );
            Assert.NotNull(hook.Native);
            Assert.Throws<ObjectDisposedException>(() => hook.Native.Connection);
            Assert.Null(operation.Database.Database.CurrentTransaction);
            Assert.True(hook.WasUnpublished);
        }

        await using var retry = new Operation(proof.Runtime, ProofDatabase.Beta);
        await using var transaction = await retry.Database.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            ProofDatabase.Beta,
            (await retry.Database.Notes.IgnoreQueryFilters().SingleAsync(Token)).Partition
        );
    }

    [Fact]
    public async Task AuthorizingSessionDefault_OnBeginningATransaction_IsRejected()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await proof.AuthorizingRoleDefaultAsync(Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.Database.BeginTransactionAsync(Token)
        );
        Assert.Contains("baseline", failure.Message, StringComparison.Ordinal);
        Assert.Null(operation.Database.Database.CurrentTransaction);
    }

    [Fact]
    public async Task CallerOpenedConnection_WithAnEfOrCallerBegunTransaction_AllowsOnlyTheEfOne()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var external = new NpgsqlConnection(proof.Runtime);
        await external.OpenAsync(Token);
        await using var operation = new Operation(
            proof.Runtime,
            ProofDatabase.Alpha,
            configure: options => options.UseNpgsql(external)
        );
        await using (
            var transaction = await operation.Database.Database.BeginTransactionAsync(Token)
        )
        {
            Assert.Equal(1, await operation.Database.Notes.IgnoreQueryFilters().CountAsync(Token));
            await transaction.CommitAsync(Token);
        }

        await using var native = await external.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.Database.UseTransactionAsync(native, Token)
        );
        Assert.Same(external, native.Connection);
        Assert.Null(operation.Database.Database.CurrentTransaction);
        await native.RollbackAsync(Token);
    }

    [Theory]
    [InlineData("ambient begin")]
    [InlineData("ambient save")]
    public async Task AmbientTransaction_WithTransactionRlsScope_IsRejected(string mode)
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        var database = operation.Database;
        if (mode == "ambient save")
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            database.Notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Ambient" });
            using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                // The save guard refuses before EF would enlist the open connection.
                var save = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    database.SaveChangesAsync(Token)
                );
                Assert.Equal(
                    "Begin the owning native PostgreSQL transaction before protected reads or writes; ambient transactions are unsupported.",
                    save.Message
                );
            }

            Assert.Same(transaction, database.Database.CurrentTransaction);
            Assert.Equal(1, await database.Notes.IgnoreQueryFilters().CountAsync(Token));
            return;
        }

        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        // Under an ambient transaction, EF refuses to begin before any interceptor runs.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.Database.BeginTransactionAsync(Token)
        );
        Assert.Equal(RelationalStrings.ConflictingAmbientTransaction, failure.Message);
        Assert.Null(database.Database.CurrentTransaction);
    }

    // Setup remembers the reset-on-close verdict only for the connection string that passed, so
    // in connection scope a context of the same type and operation scope is still refused when EF
    // opens an unsafe connection.
    [Fact]
    public async Task NoResetOnCloseConnection_AfterASafeTransactionInTheSameOperation_IsRejected()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var pool = new NoResetPool(proof);
        await using var operation = new AdoptionOperation(
            proof,
            ProofDatabase.Alpha,
            RlsScope.TransactionOrConnection
        );
        await using (var safe = await operation.Notes.Database.BeginTransactionAsync(Token))
            await safe.CommitAsync(Token);

        await using var connection = new NpgsqlConnection(pool.Connection);
        await using var notes = operation.Adopting<ConsumerDatabase>(connection);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            notes.Database.BeginTransactionAsync(Token)
        );
        Assert.Equal("Use reset-enabled Npgsql connections.", failure.Message);
        Assert.Null(notes.Database.CurrentTransaction);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    // The tenant value of transaction scope ends with its transaction, and Npgsql rolls back a
    // transaction that is still open when the connection closes. So without a reset the next
    // lease of the same backend finds no tenant, however the first lease ended.
    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("left open")]
    [InlineData("failed and left open")]
    public async Task TenantSetting_AfterATransactionOnANoResetOnCloseConnection_IsGoneForTheNextLease(
        string end
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var pool = new NoResetPool(proof);
        int backend = await pool.MarkAsync(Token);
        await using (var alpha = new Operation(pool.Connection, ProofDatabase.Alpha))
        {
            var database = alpha.Database;
            var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                ProofDatabase.Alpha,
                (await database.Notes.IgnoreQueryFilters().SingleAsync(Token)).Partition
            );
            if (end.StartsWith("failed", StringComparison.Ordinal))
                await Assert.ThrowsAsync<PostgresException>(() =>
                    database.Database.ExecuteSqlRawAsync("SELECT 1/0", Token)
                );

            if (end == "commit")
                await transaction.CommitAsync(Token);
            else if (end == "rollback")
                await transaction.RollbackAsync(Token);
        }

        // Direct ADO.NET: no Gloaming setup runs, so this is what the first lease left.
        Assert.Equal((backend, "kept", "", 0L), await pool.LeaseAsync(Token));

        await using (var beta = new Operation(pool.Connection, ProofDatabase.Beta))
        {
            await using var next = await beta.Database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                ProofDatabase.Beta,
                (await beta.Database.Notes.IgnoreQueryFilters().SingleAsync(Token)).Partition
            );
        }

        Assert.Equal((backend, "kept", "", 0L), await pool.LeaseAsync(Token));
    }

    // Without a reset, a session value that the consumer's own SQL left survives the lease.
    // Transaction setup refuses it, even when it is the operation's own tenant.
    [Theory]
    [InlineData(ProofDatabase.Alpha)]
    [InlineData(ProofDatabase.Beta)]
    public async Task SessionSetting_LeftOnANoResetOnCloseConnection_FailsTransactionSetup(
        string left
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var pool = new NoResetPool(proof);
        int backend = await pool.MarkAsync(Token, left);
        await using (var operation = new Operation(pool.Connection, ProofDatabase.Alpha))
        {
            var database = operation.Database;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.Database.BeginTransactionAsync(Token)
            );
            Assert.Null(database.Database.CurrentTransaction);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.Notes.IgnoreQueryFilters().CountAsync(Token)
            );
        }

        Assert.Equal((backend, "kept", left, 1L), await pool.LeaseAsync(Token));
    }

    [Fact]
    public async Task DirectNativeCommands_OnTheOwningTransaction_AreLimitedByThePolicy()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = new Operation(proof.Runtime, ProofDatabase.Alpha);
        await using var transaction = await operation.Database.Database.BeginTransactionAsync(
            Token
        );
        var connection = (NpgsqlConnection)operation.Database.Database.GetDbConnection();
        await using (
            var foreign = new NpgsqlCommand(
                "UPDATE workspace.\"Owned Notes\" SET body = 'Foreign' WHERE id = @id",
                connection,
                (NpgsqlTransaction)transaction.GetDbTransaction()
            )
        )
        {
            foreign.Parameters.AddWithValue("id", proof.BetaId);
            Assert.Equal(0, await foreign.ExecuteNonQueryAsync(Token));
        }

        await transaction.CreateSavepointAsync("before_bad_write", Token);
        await using (
            var transfer = new NpgsqlCommand(
                "UPDATE workspace.\"Owned Notes\" SET \"Partition\"\"Key\" = @foreign",
                connection,
                (NpgsqlTransaction)transaction.GetDbTransaction()
            )
        )
        {
            transfer.Parameters.AddWithValue("foreign", ProofDatabase.Beta);
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                transfer.ExecuteNonQueryAsync(Token)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        }

        await transaction.RollbackToSavepointAsync("before_bad_write", Token);
        Assert.Equal(1, await operation.Database.Notes.IgnoreQueryFilters().CountAsync(Token));
        await transaction.CommitAsync(Token);
    }

    [Fact]
    public async Task PolicyTenantComparison_WithACaseInsensitiveColumnCollation_StaysExact()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await proof.PoliciesAsync(false, Token);
        await proof.AdminSqlAsync(
            """
            CREATE COLLATION workspace.case_insensitive (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
            ALTER TABLE workspace."Owned Notes" ALTER COLUMN "Partition""Key" TYPE text COLLATE workspace.case_insensitive;
            INSERT INTO workspace."Owned Notes" (id, "Partition""Key", body) VALUES
                ('00000000-0000-0000-0000-000000000001', 'TENANT:CASE', 'Upper'),
                ('00000000-0000-0000-0000-000000000002', 'tenant:case', 'Lower');
            """,
            Token
        );
        await proof.PoliciesAsync(true, Token);
        await using var operation = new Operation(proof.Runtime, "tenant:case");
        await using var transaction = await operation.Database.Database.BeginTransactionAsync(
            Token
        );
        Assert.Equal("Lower", (await operation.Database.Notes.SingleAsync(Token)).Body);
        Assert.Equal(
            "tenant:case",
            (await operation.Database.Notes.IgnoreQueryFilters().SingleAsync(Token)).Partition
        );
    }

    [Fact]
    public async Task UnselectedContext_WithoutAnOperationTenantOrTransaction_Executes()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        var services = new ServiceCollection();
        services.AddPostgresTenantRowSecurity<PlainDatabase>();
        using var provider = services.BuildServiceProvider();
        var options = new DbContextOptionsBuilder<PlainDatabase>().UseNpgsql(proof.Runtime);
        options.UseRls<PlainDatabase>(provider);
        await using var database = new PlainDatabase(options.Options);
        Assert.Equal(
            42,
            await database.Database.SqlQueryRaw<int>("SELECT 42 AS \"Value\"").SingleAsync(Token)
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            42,
            await database.Database.SqlQueryRaw<int>("SELECT 42 AS \"Value\"").SingleAsync(Token)
        );
    }

    // The verifier certifies the applied policy and the restricted runtime login; removing the
    // policy fails it and exposes every row, and applying it again restores both.
    [Fact]
    public async Task RemovedPolicies_UntilAppliedAgain_FailVerification()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        using var tenancy = new TenantContextAccessor();
        await using var model = new ConsumerDatabase(
            new DbContextOptionsBuilder<ConsumerDatabase>().UseNpgsql(proof.Admin).Options,
            tenancy
        );
        Assert.Single(await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token));
        await proof.PoliciesAsync(false, Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            "workspace.\"Owned Notes\": ROW LEVEL SECURITY is not enabled.",
            failure.Message,
            StringComparison.Ordinal
        );
        await using (var disabled = new Operation(proof.Runtime, ProofDatabase.Alpha))
        {
            await using var transaction = await disabled.Database.Database.BeginTransactionAsync(
                Token
            );
            Assert.Equal(2, await disabled.Database.Notes.IgnoreQueryFilters().CountAsync(Token));
        }

        await proof.PoliciesAsync(true, Token);
        Assert.Single(await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token));
        await using var enabled = new Operation(proof.Runtime, ProofDatabase.Alpha);
        await using var read = await enabled.Database.Database.BeginTransactionAsync(Token);
        Assert.Equal(1, await enabled.Database.Notes.IgnoreQueryFilters().CountAsync(Token));
    }

    private sealed class PlainDatabase(DbContextOptions<PlainDatabase> options)
        : DbContext(options);

    private sealed class CancelAfterStarting(CancellationTokenSource source)
        : DbTransactionInterceptor
    {
        internal DbTransaction? Native { get; private set; }
        internal bool WasUnpublished { get; private set; }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            Native = result;
            WasUnpublished = eventData.Context!.Database.CurrentTransaction is null;
            source.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    // One backend whose session is never reset. A marker on the session proves that no reset ran
    // between two leases.
    private sealed class NoResetPool(ProofDatabase proof) : IAsyncDisposable
    {
        internal string Connection { get; } =
            new NpgsqlConnectionStringBuilder(proof.Runtime)
            {
                NoResetOnClose = true,
            }.ConnectionString;

        internal async Task<int> MarkAsync(CancellationToken token, string tenant = "")
        {
            await using var connection = new NpgsqlConnection(Connection);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(
                """
                SELECT pg_backend_pid(), set_config('consumer.marker', 'kept', false),
                    set_config(@setting, @tenant, false)
                """,
                connection
            );
            command.Parameters.AddWithValue("setting", ProofDatabase.Setting);
            command.Parameters.AddWithValue("tenant", tenant);
            return (int)(await command.ExecuteScalarAsync(token))!;
        }

        internal async Task<(int Backend, string Marker, string Tenant, long Rows)> LeaseAsync(
            CancellationToken token
        )
        {
            await using var connection = new NpgsqlConnection(Connection);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(
                """
                SELECT pg_backend_pid(), COALESCE(current_setting('consumer.marker', true), ''),
                    COALESCE(current_setting(@setting, true), ''),
                    (SELECT count(*) FROM workspace."Owned Notes")
                """,
                connection
            );
            command.Parameters.AddWithValue("setting", ProofDatabase.Setting);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3)
            );
        }

        public ValueTask DisposeAsync()
        {
            using var connection = new NpgsqlConnection(Connection);
            NpgsqlConnection.ClearPool(connection);
            return ValueTask.CompletedTask;
        }
    }
}
