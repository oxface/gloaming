using System.Data;
using System.Data.Common;
using System.Transactions;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// RlsScope.TransactionOrConnection: reads, raw SQL and bulk statements outside a transaction on
// connections EF opened. ProofDatabase pools one physical connection, so every step below that
// opens a connection leases the same backend, and Npgsql's reset-on-close runs between leases.
public sealed class ConnectionScopeTests(PostgreSqlFixture postgres)
{
    private const string ProbeSql = """
        SELECT pg_backend_pid() AS "Pid",
            NULLIF(current_setting('consumer.partition_key', true), '') AS "Setting"
        """;

    private const string ResetMarker = "gloaming_reset_marker";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Operation Open(
        ProofDatabase proof,
        string? partition,
        bool validateWrites = true,
        Action<DbContextOptionsBuilder>? configure = null
    ) =>
        new(
            proof.Runtime,
            partition,
            validateWrites: validateWrites,
            configure: configure,
            scope: RlsScope.TransactionOrConnection
        );

    // Run once on each branch of Npgsql's reset on close: DISCARD ALL, the default, and the
    // reset that keeps automatically prepared statements. Each probe shows which one ran.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PooledBackend_SharedByInterleavedContexts_NeverExposesAnotherTenant(
        bool autoPrepare
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, autoPrepare, Token);
        var (backend, baseline, _) = await PoolProbeAsync(proof);
        Assert.Null(baseline);

        foreach (
            string? partition in new[]
            {
                ProofDatabase.Alpha,
                ProofDatabase.Beta,
                "tenantless",
                "unselected",
                null,
                ProofDatabase.Alpha,
                "unselected",
                ProofDatabase.Beta,
            }
        )
        {
            if (partition == "unselected")
            {
                // An unselected context with the same options performs no setup and sees the
                // reset backend; so does any other lease of the pool.
                await using var plain = PlainDatabase.Create(proof.Runtime);
                var seen = await plain.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token);
                Assert.Equal(backend, seen.Pid);
                Assert.Null(seen.Setting);
                continue;
            }

            await using var operation = Open(proof, partition);
            var database = operation.Database;
            if (partition is null or "tenantless")
            {
                // Setup requires the operation tenant; the rejected open is closed again.
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                    database.Notes.IgnoreQueryFilters().CountAsync(Token)
                );
                Assert.Equal(ConnectionState.Closed, database.Database.GetDbConnection().State);
            }
            else
            {
                var probe = await database.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token);
                Assert.Equal(backend, probe.Pid);
                Assert.Equal(partition, probe.Setting);
                Assert.Equal(
                    [partition],
                    await database
                        .Notes.IgnoreQueryFilters()
                        .Select(row => row.Partition)
                        .ToArrayAsync(Token)
                );
                Assert.Null(database.Database.CurrentTransaction);
            }

            var (reused, setting, kept) = await PoolProbeAsync(proof);
            Assert.Equal(backend, reused);
            Assert.Null(setting);
            Assert.Equal(autoPrepare, kept);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TenantSetting_OnAConnectionOpenedOutsideATransaction_StaysTheSameThroughTransactions(
        bool asynchronous
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using var operation = Open(proof, ProofDatabase.Alpha);
        var database = operation.Database;
        if (asynchronous)
            await database.Database.OpenConnectionAsync(Token);
        else
            database.Database.OpenConnection();

        var session = await database.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token);
        Assert.Equal(ProofDatabase.Alpha, session.Setting);
        foreach (bool commit in new[] { true, false })
        {
            await using (
                var transaction = asynchronous
                    ? await database.Database.BeginTransactionAsync(Token)
                    : database.Database.BeginTransaction()
            )
            {
                var local = await database.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token);
                Assert.Equal(session, local);
                database.Notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Saved" });
                await database.SaveChangesAsync(Token);
                if (commit)
                    await transaction.CommitAsync(Token);
                else
                    await transaction.RollbackAsync(Token);
            }

            // Ending the transaction leaves the same session tenant on the same backend.
            Assert.Equal(
                session,
                await database.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token)
            );
            database.ChangeTracker.Clear();
        }

        Assert.Equal(2, await database.Notes.IgnoreQueryFilters().CountAsync(Token));

        // A session value changed behind EF is not the tenant this interceptor initialized.
        var connection = (NpgsqlConnection)database.Database.GetDbConnection();
        await using (
            var forge = new NpgsqlCommand(
                "SELECT set_config('consumer.partition_key', @tenant, false)",
                connection
            )
        )
        {
            forge.Parameters.AddWithValue("tenant", ProofDatabase.Beta);
            await forge.ExecuteScalarAsync(Token);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (asynchronous)
                await database.Database.BeginTransactionAsync(Token);
            else
                database.Database.BeginTransaction();
        });
        Assert.Contains("baseline", failure.Message, StringComparison.Ordinal);
        Assert.Null(database.Database.CurrentTransaction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TenantSetting_AfterCloseOrCancellation_IsCleared(bool autoPrepare)
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, autoPrepare, Token);
        var (backend, _, _) = await PoolProbeAsync(proof);
        var cleared = (backend, (string?)null, autoPrepare);
        await using (var operation = Open(proof, ProofDatabase.Alpha))
        {
            var database = operation.Database;
            await database.Database.OpenConnectionAsync(Token);
            Assert.Equal(
                ProofDatabase.Alpha,
                (await database.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token)).Setting
            );
            await database.Database.CloseConnectionAsync();
            Assert.Equal(cleared, await PoolProbeAsync(proof));

            // A connection reopened outside EF has no record, so the guard rejects it.
            await database.Database.GetDbConnection().OpenAsync(Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.Notes.CountAsync(Token)
            );
            await database.Database.GetDbConnection().CloseAsync();

            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
            cancelled.CancelAfter(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                database
                    .Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\" FROM pg_sleep(30)")
                    .ToArrayAsync(cancelled.Token)
            );
            Assert.Equal(ConnectionState.Closed, database.Database.GetDbConnection().State);
        }

        Assert.Equal(cleared, await PoolProbeAsync(proof));

        // Cancellation of the setup itself closes the opened connection before EF uses it.
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using (
            var operation = Open(proof, ProofDatabase.Alpha, configure: options =>
                options.AddInterceptors(new CancelAfterOpening(source))
            )
        )
        {
            var database = operation.Database;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                database.Notes.CountAsync(source.Token)
            );
            Assert.Equal(ConnectionState.Closed, database.Database.GetDbConnection().State);
            Assert.Equal(
                ProofDatabase.Alpha,
                (await database.Database.SqlQueryRaw<Probe>(ProbeSql).SingleAsync(Token)).Setting
            );
        }

        Assert.Equal(cleared, await PoolProbeAsync(proof));
    }

    // A failed session setup closes the connection before EF counts the open, on the
    // synchronous path as on the asynchronous one, so the context can't use an unverified
    // session.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connection_WhenSessionSetupFails_IsClosed(bool asynchronous)
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await proof.AuthorizingRoleDefaultAsync(Token);
        await using var operation = Open(proof, ProofDatabase.Alpha);
        var database = operation.Database;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (asynchronous)
                await database.Database.OpenConnectionAsync(Token);
            else
                database.Database.OpenConnection();
        });
        Assert.Equal(
            "RLS requires an empty tenant baseline and successful tenant setup.",
            failure.Message
        );
        Assert.Equal(ConnectionState.Closed, database.Database.GetDbConnection().State);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.Notes.IgnoreQueryFilters().CountAsync(Token)
        );
    }

    // A split query runs one command per included collection on the one connection EF opened.
    // The session record covers every command, and the policy hides a foreign child row from
    // the second command too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitQuery_WithConnectionRlsScope_RunsEveryCommandOnTheInitializedConnection(
        bool asynchronous
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(
            postgres,
            FolderDatabase.ProvisionAsync,
            FolderDatabase.Tables,
            Token
        );
        var trace = new CommandTrace();
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddDbContext<FolderDatabase>(options =>
            options
                .UseNpgsql(proof.Runtime, npgsql =>
                    npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)
                )
                .AddInterceptors(trace)
        );
        services.AddPostgresTenantRowSecurity<FolderDatabase>(RlsScope.TransactionOrConnection);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        await using var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(ProofDatabase.Alpha)));
        var database = scope.ServiceProvider.GetRequiredService<FolderDatabase>();

        var query = database.Folders.Include(folder => folder.Files).OrderBy(folder => folder.Name);
        var folders = asynchronous ? await query.ToListAsync(Token) : query.ToList();
        var folder = Assert.Single(folders);
        Assert.Equal("Alpha folder", folder.Name);
        Assert.Equal(["Alpha file"], folder.Files.Select(file => file.Name));
        Assert.Equal((1, 2), (trace.Opens, trace.Readers));
        Assert.Null(database.Database.CurrentTransaction);
    }

    // The session record belongs to one context type's interceptor. A context of another
    // selected type on that connection sees the session tenant as a non-empty baseline and is
    // refused, whatever its tenant; it joins the first context's transaction by adoption.
    [Fact]
    public async Task AnotherSelectedContextType_OnAnInitializedConnection_IsRejected()
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(
            proof,
            ProofDatabase.Alpha,
            RlsScope.TransactionOrConnection
        );
        var notes = operation.Notes;
        await notes.Database.OpenConnectionAsync(Token);
        var connection = notes.Database.GetDbConnection();
        await using var journal = operation.Adopting<JournalDatabase>(connection);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            journal.Database.BeginTransactionAsync(Token)
        );
        Assert.Equal(
            "RLS requires an empty tenant baseline and successful tenant setup.",
            failure.Message
        );
        Assert.Null(journal.Database.CurrentTransaction);

        await using var transaction = await notes.Database.BeginTransactionAsync(Token);
        await journal.Database.UseTransactionAsync(transaction.GetDbTransaction(), Token);
        Assert.Equal(1, await journal.Entries.IgnoreQueryFilters().CountAsync(Token));
        await transaction.RollbackAsync(Token);
    }

    // The one exception to that refusal: another context of the same type in the same operation
    // scope shares the scoped interceptor and its session record, so it reads on the initialized
    // connection without a transaction. A context of that type built for another operation scope
    // and tenant has no record for the connection: its read needs a transaction, and its begin
    // sees the first tenant as a non-empty baseline.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitializedSession_ForASecondContextOfTheSameType_IsSharedOnlyInTheSameOperation(
        bool asynchronous
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new AdoptionOperation(
            proof,
            ProofDatabase.Alpha,
            RlsScope.TransactionOrConnection
        );
        await using var other = new AdoptionOperation(
            proof,
            ProofDatabase.Beta,
            RlsScope.TransactionOrConnection
        );
        var notes = operation.Notes;
        await notes.Database.OpenConnectionAsync(Token);
        var connection = notes.Database.GetDbConnection();

        await using var sibling = operation.Adopting<ConsumerDatabase>(connection);
        var bodies = sibling.Notes.IgnoreQueryFilters().Select(row => row.Body);
        Assert.Equal(["Alpha"], asynchronous ? await bodies.ToArrayAsync(Token) : bodies.ToArray());
        Assert.Null(sibling.Database.CurrentTransaction);

        await using var foreign = other.Adopting<ConsumerDatabase>(connection);
        var read = asynchronous
            ? await Record.ExceptionAsync(() =>
                foreign.Notes.IgnoreQueryFilters().CountAsync(Token)
            )
            : Record.Exception(() => foreign.Notes.IgnoreQueryFilters().Count());
        Assert.Contains(
            "Begin the owning native PostgreSQL transaction",
            Assert.IsType<InvalidOperationException>(read).Message,
            StringComparison.Ordinal
        );
        var begin = asynchronous
            ? await Record.ExceptionAsync(() => foreign.Database.BeginTransactionAsync(Token))
            : Record.Exception(() => foreign.Database.BeginTransaction());
        Assert.Equal(
            "RLS requires an empty tenant baseline and successful tenant setup.",
            Assert.IsType<InvalidOperationException>(begin).Message
        );
        Assert.Null(foreign.Database.CurrentTransaction);
    }

    [Fact]
    public async Task CallerOpenedConnection_WithConnectionRlsScope_RequiresATransaction()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using (var external = new NpgsqlConnection(proof.Runtime))
        {
            await external.OpenAsync(Token);
            await using var operation = Open(proof, ProofDatabase.Alpha, configure: options =>
                options.UseNpgsql(external)
            );
            var database = operation.Database;
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.Notes.IgnoreQueryFilters().CountAsync(Token)
            );
            Assert.Contains("transaction", failure.Message, StringComparison.Ordinal);

            await using (var transaction = await database.Database.BeginTransactionAsync(Token))
            {
                Assert.Equal(1, await database.Notes.IgnoreQueryFilters().CountAsync(Token));
                await transaction.CommitAsync(Token);
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.Notes.IgnoreQueryFilters().CountAsync(Token)
            );
            await using var inspect = new NpgsqlCommand(
                "SELECT NULLIF(current_setting('consumer.partition_key', true), '')",
                external
            );
            Assert.IsType<DBNull>(await inspect.ExecuteScalarAsync(Token));
        }

        // A supplied connection that is still closed is opened by EF, so connection scope applies.
        await using var closed = new NpgsqlConnection(proof.Runtime);
        await using var supplied = Open(proof, ProofDatabase.Alpha, configure: options =>
            options.UseNpgsql(closed)
        );
        Assert.Equal(1, await supplied.Database.Notes.IgnoreQueryFilters().CountAsync(Token));
    }

    [Fact]
    public async Task ReadsRawSqlAndBulkStatements_WithConnectionRlsScope_AreLimitedByThePolicy()
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        await using (var operation = Open(proof, ProofDatabase.Alpha, validateWrites: false))
        {
            var database = operation.Database;
            Assert.Equal(1, await database.Notes.IgnoreQueryFilters().CountAsync(Token));
            Assert.Equal(
                1,
                await database
                    .Database.SqlQueryRaw<int>(
                        "SELECT count(*)::int AS \"Value\" FROM workspace.\"Owned Notes\""
                    )
                    .SingleAsync(Token)
            );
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
                0,
                await database.Database.ExecuteSqlAsync(
                    $"UPDATE workspace.\"Owned Notes\" SET body = 'Foreign' WHERE id = {proof.BetaId}",
                    Token
                )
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
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                database
                    .Notes.IgnoreQueryFilters()
                    .ExecuteUpdateAsync(
                        change => change.SetProperty(row => row.Partition, ProofDatabase.Beta),
                        Token
                    )
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
            failure = await Assert.ThrowsAsync<PostgresException>(() =>
                database.Database.ExecuteSqlAsync(
                    $"INSERT INTO workspace.\"Owned Notes\" (id, \"Partition\"\"Key\", body) VALUES ({Guid.NewGuid()}, {ProofDatabase.Beta}, 'Forged')",
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);

            // Saves still need the caller's transaction.
            database.Notes.Add(new Note { Partition = ProofDatabase.Alpha, Body = "Not saved" });
            var save = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
            Assert.Contains("transaction", save.Message, StringComparison.Ordinal);
        }

        await using var beta = Open(proof, ProofDatabase.Beta);
        Assert.Equal("Beta", (await beta.Database.Notes.SingleAsync(Token)).Body);
        await using var alpha = Open(proof, ProofDatabase.Alpha);
        Assert.Equal("Changed", (await alpha.Database.Notes.SingleAsync(Token)).Body);
    }

    [Theory]
    [InlineData("adopted")]
    [InlineData("ambient")]
    [InlineData("ambient after open")]
    [InlineData("enlisted after open")]
    [InlineData("reset")]
    public async Task UnsupportedTransactionOrPoolMode_WithConnectionRlsScope_IsRejected(
        string mode
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        var settings = new NpgsqlConnectionStringBuilder(proof.Runtime)
        {
            NoResetOnClose = mode == "reset",
        };
        try
        {
            await using var operation = new Operation(
                settings.ConnectionString,
                ProofDatabase.Alpha,
                scope: RlsScope.TransactionOrConnection
            );
            var database = operation.Database;
            if (mode == "adopted")
            {
                await database.Database.OpenConnectionAsync(Token);
                await using var native = await (
                    (NpgsqlConnection)database.Database.GetDbConnection()
                ).BeginTransactionAsync(Token);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    database.Database.UseTransactionAsync(native, Token)
                );
                Assert.Null(database.Database.CurrentTransaction);
                await native.RollbackAsync(Token);
                return;
            }

            if (mode is "ambient after open" or "enlisted after open")
            {
                // The initialized session reads until an ambient transaction is current.
                await database.Database.OpenConnectionAsync(Token);
                Assert.Equal(1, await database.Notes.IgnoreQueryFilters().CountAsync(Token));
            }

            using var ambient = mode.StartsWith("ambient", StringComparison.Ordinal)
                ? new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)
                : null;

            // An explicitly enlisted transaction is not Transaction.Current, but it is the same
            // System.Transactions transaction on the connection, so it is rejected the same way.
            // EF enlists only an open connection, so the session is already initialized.
            using var enlisted =
                mode == "enlisted after open" ? new CommittableTransaction() : null;
            if (enlisted is not null)
                database.Database.EnlistTransaction(enlisted);

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.Notes.IgnoreQueryFilters().CountAsync(Token)
            );
            Assert.Equal(
                mode switch
                {
                    "ambient" =>
                        "RLS connection scope needs a native PostgreSQL connection that EF opened; ambient transactions are unsupported.",
                    "ambient after open" or "enlisted after open" =>
                        "Begin the owning native PostgreSQL transaction before protected reads or writes; ambient transactions are unsupported.",
                    _ => "Use reset-enabled Npgsql connections.",
                },
                failure.Message
            );
            Assert.Null(database.Database.CurrentTransaction);
        }
        finally
        {
            using var pool = new NpgsqlConnection(settings.ConnectionString);
            NpgsqlConnection.ClearPool(pool);
        }
    }

    [Fact]
    public void RlsScope_WithAnUnknownValue_IsRejectedAtRegistration() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddPostgresTenantRowSecurity<ConsumerDatabase>((RlsScope)0)
        );

    [Fact]
    public void RlsScope_OnASecondRegistrationForOneContext_IsRefusedNamingTheContext()
    {
        var services = new ServiceCollection();
        services.AddPostgresTenantRowSecurity<ConsumerDatabase>();
        var registered = services.ToArray();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresTenantRowSecurity<ConsumerDatabase>(
                RlsScope.TransactionOrConnection
            )
        );

        Assert.Contains(
            $"{nameof(PostgresTenantRegistration.AddPostgresTenantRowSecurity)}<{typeof(ConsumerDatabase).FullName}>",
            refusal.Message
        );
        Assert.Equal(registered, services);
    }

    // Reads the backend and its setting, and whether a SQL-level prepared statement from an
    // earlier lease survived the reset: DISCARD ALL deallocates it, the reset that keeps
    // Npgsql's prepared statements doesn't. Marks the backend again when it didn't survive.
    private static async Task<(int Pid, string? Setting, bool Kept)> PoolProbeAsync(
        ProofDatabase proof
    )
    {
        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);
        (int Pid, string? Setting, bool Kept) seen;
        await using (
            var command = new NpgsqlCommand(
                $"""
                SELECT probe."Pid", probe."Setting", EXISTS (
                    SELECT 1 FROM pg_prepared_statements WHERE name = '{ResetMarker}')
                FROM ({ProbeSql}) AS probe
                """,
                connection
            )
        )
        {
            await using var reader = await command.ExecuteReaderAsync(Token);
            Assert.True(await reader.ReadAsync(Token));
            seen = (
                reader.GetInt32(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetBoolean(2)
            );
        }

        if (!seen.Kept)
        {
            await using var mark = new NpgsqlCommand(
                $"PREPARE {ResetMarker} AS SELECT 1",
                connection
            );
            await mark.ExecuteNonQueryAsync(Token);
        }

        return seen;
    }

    private sealed record Probe
    {
        public int Pid { get; init; }
        public string? Setting { get; init; }
    }

    private sealed class PlainDatabase(DbContextOptions<PlainDatabase> options) : DbContext(options)
    {
        internal static PlainDatabase Create(string connection)
        {
            var services = new ServiceCollection();
            services.AddPostgresTenantRowSecurity<PlainDatabase>(RlsScope.TransactionOrConnection);
            var provider = services.BuildServiceProvider();
            var options = new DbContextOptionsBuilder<PlainDatabase>().UseNpgsql(connection);
            options.UseRls<PlainDatabase>(provider);
            return new PlainDatabase(options.Options);
        }
    }

    private sealed class CancelAfterOpening(CancellationTokenSource source)
        : IDbConnectionInterceptor
    {
        public Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            source.Cancel();
            return Task.CompletedTask;
        }
    }

    // Counts the connections EF opens and the readers it executes, after RLS interception.
    private sealed class CommandTrace : DbCommandInterceptor, IDbConnectionInterceptor
    {
        internal int Opens { get; private set; }
        internal int Readers { get; private set; }

        public void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            Opens++;

        public Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Opens++;
            return Task.CompletedTask;
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            Readers++;
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            Readers++;
            return ValueTask.FromResult(result);
        }
    }

    // Two policy-only tables with a collection navigation. Alpha's folder also holds Beta's
    // file, so only the policy on the child table hides it.
    private sealed class FolderDatabase(DbContextOptions<FolderDatabase> options)
        : DbContext(options)
    {
        internal const string Tables = "workspace.folders, workspace.folder_files";

        internal DbSet<Folder> Folders => Set<Folder>();

        internal static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
        {
            await proof.AdminSqlAsync(
                $"""
                CREATE SCHEMA workspace;
                CREATE TABLE workspace.folders (id uuid PRIMARY KEY, tenant_key text, name text NOT NULL);
                CREATE TABLE workspace.folder_files (id uuid PRIMARY KEY,
                    folder_id uuid NOT NULL REFERENCES workspace.folders, tenant_key text,
                    name text NOT NULL);
                INSERT INTO workspace.folders VALUES
                    ('a0000000-0000-0000-0000-000000000001', '{Literal(
                    ProofDatabase.Alpha
                )}', 'Alpha folder'),
                    ('b0000000-0000-0000-0000-000000000001', '{Literal(
                    ProofDatabase.Beta
                )}', 'Beta folder');
                INSERT INTO workspace.folder_files VALUES
                    (gen_random_uuid(), 'a0000000-0000-0000-0000-000000000001', '{Literal(
                    ProofDatabase.Alpha
                )}', 'Alpha file'),
                    (gen_random_uuid(), 'a0000000-0000-0000-0000-000000000001', '{Literal(
                    ProofDatabase.Beta
                )}', 'Beta file'),
                    (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', '{Literal(
                    ProofDatabase.Beta
                )}', 'Beta file');
                """,
                token
            );
            await using var database = new FolderDatabase(
                new DbContextOptionsBuilder<FolderDatabase>().UseNpgsql(proof.Admin).Options
            );
            await TenantRowSecurityInventory.ApplyAsync(database, token);
        }

        private static string Literal(string value) =>
            value.Replace("'", "''", StringComparison.Ordinal);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var folders = modelBuilder.Entity<Folder>().ToTable("folders", "workspace");
            folders.Property(row => row.Id).HasColumnName("id");
            folders.Property(row => row.TenantKey).HasColumnName("tenant_key");
            folders.Property(row => row.Name).HasColumnName("name");
            folders.HasMany(row => row.Files).WithOne().HasForeignKey(row => row.FolderId);
            folders.WithRlsPolicy(nameof(Folder.TenantKey));
            var files = modelBuilder.Entity<FolderFile>().ToTable("folder_files", "workspace");
            files.Property(row => row.Id).HasColumnName("id");
            files.Property(row => row.FolderId).HasColumnName("folder_id");
            files.Property(row => row.TenantKey).HasColumnName("tenant_key");
            files.Property(row => row.Name).HasColumnName("name");
            files.WithRlsPolicy(nameof(FolderFile.TenantKey));
            modelBuilder.HasRlsSetting(ProofDatabase.Setting);
        }
    }

    private sealed class Folder
    {
        public Guid Id { get; set; }
        public string? TenantKey { get; set; }
        public string Name { get; set; } = "";
        public List<FolderFile> Files { get; } = [];
    }

    private sealed class FolderFile
    {
        public Guid Id { get; set; }
        public Guid FolderId { get; set; }
        public string? TenantKey { get; set; }
        public string Name { get; set; } = "";
    }
}
