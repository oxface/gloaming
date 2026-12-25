using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Transactions;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.StorageVerification;
using Gloaming.StorageVerification.StorageAuthoring;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Persistence.Postgres.Tests;

// The one storage verification over a row security registration. What each rule finds is proved in
// InventoryTests and RlsRulesTests; both ways to verify share those rules.
public sealed class RegisteredRowSecurityTests(PostgreSqlFixture postgres)
{
    private const string Audit = "workspace.ledger_audit";
    private static readonly string Name = $"tenant row security of {typeof(LedgerDatabase)}";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // No operation established a tenant, and the context's own connection string leads nowhere: the
    // checks need neither.
    [Fact]
    public async Task DeployedRowSecurity_WithNoTenantCurrent_PassesVerification()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);

        Assert.Equal(
            [Name],
            await services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );
    }

    [Theory]
    [InlineData($"DROP POLICY gloaming_tenant ON {Audit}", Audit)]
    [InlineData($"CREATE POLICY extra ON {Audit} USING (true)", Audit)]
    [InlineData($"ALTER TABLE {Audit} DISABLE ROW LEVEL SECURITY", Audit)]
    [InlineData($"ALTER TABLE {Audit} NO FORCE ROW LEVEL SECURITY", Audit)]
    [InlineData($"GRANT TRUNCATE ON {Audit} TO @role", Audit)]
    [InlineData($"ALTER TABLE {Audit} OWNER TO @role", Audit)]
    [InlineData("ALTER ROLE @role BYPASSRLS", "@role")]
    [InlineData("ALTER ROLE @role SUPERUSER", "@role")]
    public async Task Violation_OfADeploymentRule_FailsVerificationNamingItsTableOrRole(
        string fault,
        string named
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);
        await services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token);
        await proof.AdminSqlAsync(OfRole(fault), Token);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        string[] lines = failure.Message.Split("\n- ")[1..];
        await using var model = LedgerModel(proof.Admin);
        await connection.CloseAsync(); // The proof's pool has one connection.
        Assert.Equal(
            (await ProofDatabase.ViolationsAsync(model, proof.Runtime, Token)).Select(violation =>
                $"{Name}: {violation}"
            ),
            lines
        );
        Assert.Contains(lines, line => line.Contains(OfRole(named), StringComparison.Ordinal));

        string OfRole(string text) => text.Replace("@role", proof.Role, StringComparison.Ordinal);
    }

    // The policies are right in both cases, so only the check of the login refuses. The switched
    // session has the runtime login's rights, and its next RESET ROLE has the superuser's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MigrationLogin_AsItselfOrSwitchedToTheRuntimeRole_FailsVerification(
        bool switched
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Admin);
        string role = new NpgsqlConnectionStringBuilder(proof.Admin).Username!;
        if (switched)
            await ExecuteAsync(connection, $"SET ROLE {proof.Role}");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        Assert.All(failure.Message.Split("\n- ")[1..], line =>
            Assert.StartsWith($"{Name}: ", line, StringComparison.Ordinal)
        );
        Assert.Contains(role, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestrictivePolicy_OnASelectedTable_PassesVerification()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await proof.AdminSqlAsync(
            $"CREATE POLICY narrow ON {Audit} AS RESTRICTIVE FOR DELETE USING (false)",
            Token
        );
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);

        Assert.Equal(
            [Name],
            await services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );
    }

    // The policy is missing too, but the checks that would find it can't run.
    [Fact]
    public async Task RuntimeLogin_WithoutTemporaryPrivilege_EndsVerificationWithoutADifference()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        string database = new NpgsqlConnectionStringBuilder(proof.Admin).Database!;
        await proof.AdminSqlAsync(
            $"REVOKE TEMPORARY ON DATABASE {database} FROM PUBLIC; DROP POLICY gloaming_tenant ON {Audit}",
            Token
        );
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        Assert.Contains("TEMPORARY", failure.Message, StringComparison.Ordinal);
        Assert.Contains(database, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Name, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_AfterAPassedOrFailedVerification_IsAsTheCallerLeftIt(bool fails)
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        if (fails)
            await proof.AdminSqlAsync($"DROP POLICY gloaming_tenant ON {Audit}", Token);

        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);
        await ExecuteAsync(
            connection,
            """
            SET search_path = workspace, public;
            SET quote_all_identifiers = on;
            SET default_transaction_isolation = 'serializable';
            CREATE TEMPORARY TABLE kept (id int);
            """
        );
        string before = await SessionAsync(connection);

        var failure = await Record.ExceptionAsync(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        if (fails)
            Assert.Contains(
                Audit,
                Assert.IsType<InvalidOperationException>(failure).Message,
                StringComparison.Ordinal
            );
        else
            Assert.Null(failure);

        Assert.Equal(before, await SessionAsync(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerTransaction_BegunThroughNpgsqlOrAsText_IsRejectedAndKeepsItsWork(
        bool asText
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);
        await using var transaction = asText ? null : await connection.BeginTransactionAsync(Token);
        if (asText)
            await ExecuteAsync(connection, "BEGIN");

        await ExecuteAsync(connection, "CREATE TEMPORARY TABLE kept (id int)");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        if (transaction is null)
            await ExecuteAsync(connection, "COMMIT");
        else
            await transaction.CommitAsync(Token);

        await ExecuteAsync(connection, "INSERT INTO kept VALUES (1)");
        await services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token);
    }

    // The connection opened before the ambient transaction and has no part in it.
    [Fact]
    public async Task AmbientTransaction_AroundVerification_IsRejected()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
            );

        await services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token);
    }

    // The same connection passes once the caller opens it.
    [Fact]
    public async Task ClosedConnection_OnVerification_IsRejectedAndStaysClosed()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var connection = new NpgsqlConnection(proof.Runtime);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(Token);
        await services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token);
    }

    // The connection behind the wrapper would pass.
    [Fact]
    public async Task ConnectionThatIsNotNpgsqls_OnVerification_IsRejected()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Ledger();
        await using var native = await OpenAsync(proof.Runtime);
        await using var wrapper = new WrappingConnection(native);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(wrapper, Token)
        );

        await services.VerifyGloamingStorageAsync<LedgerDatabase>(native, Token);
    }

    // The database is in order, so a context that could be created would pass.
    [Fact]
    public async Task ContextThatNeedsATenant_ToBeCreatedForVerification_IsRejectedWithTheCause()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await AssertRejectedAsync<TenantInConstructor>();
        await AssertRejectedAsync<TenantInOnConfiguring>();

        async Task AssertRejectedAsync<TContext>()
            where TContext : DbContext
        {
            await using var services = Services<TContext>();
            await using var connection = await OpenAsync(proof.Runtime);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                services.VerifyGloamingStorageAsync<TContext>(connection, Token)
            );
            Assert.Contains(typeof(TContext).ToString(), failure.Message, StringComparison.Ordinal);

            await using var scope = services.CreateAsyncScope();
            var cause = Assert.Throws<InvalidOperationException>(() =>
                scope.ServiceProvider.GetRequiredService<ITenantContextAccessor>().Current
            );
            Assert.Equal(cause.Message, failure.InnerException?.Message);
        }
    }

    // As for a context that the application builds by hand, with UseRls.
    [Fact]
    public async Task ContextThatIsNotRegistered_OnVerification_IsRejectedByItsName()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = new ServiceCollection()
            .AddPostgresTenantRowSecurity<LedgerDatabase>()
            .BuildServiceProvider(validateScopes: true);
        await using var connection = await OpenAsync(proof.Runtime);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<LedgerDatabase>(connection, Token)
        );

        Assert.Contains(
            typeof(LedgerDatabase).ToString(),
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.NotNull(failure.InnerException);
    }

    [Fact]
    public async Task ContextThatSelectsNoTable_OnVerification_IsRejectedByItsName()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Services<NothingSelected>();
        Assert.Single(services.GetKeyedServices<IStorageVerification>(typeof(NothingSelected)));
        await using var connection = await OpenAsync(proof.Runtime);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<NothingSelected>(connection, Token)
        );

        Assert.Contains(nameof(NothingSelected), failure.Message, StringComparison.Ordinal);
    }

    // VerifyAsync refuses its context argument; the one call has none.
    [Fact]
    public async Task ContextWithATooLongSchemaName_OnVerification_IsRejectedByItsName()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var services = Services<TooLongSchema>();
        await using var connection = await OpenAsync(proof.Runtime);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<TooLongSchema>(connection, Token)
        );

        Assert.Contains(
            typeof(TooLongSchema).ToString(),
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.IsType<ArgumentException>(failure.InnerException);
    }

    private static ServiceProvider Ledger() => Services<LedgerDatabase>();

    private static ServiceProvider Services<TContext>()
        where TContext : DbContext
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantContextAccessor, TenantContextAccessor>();
        services.AddDbContext<TContext>(options => options.UseNpgsql("Host=unused.invalid"));
        services.AddPostgresTenantRowSecurity<TContext>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static LedgerDatabase LedgerModel(string connection) =>
        new(
            new DbContextOptionsBuilder<LedgerDatabase>().UseNpgsql(connection).Options,
            new TenantContextAccessor()
        );

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    // Everything a later command on the session would see: its roles, every setting that differs
    // from the server's, the tenant setting and its temporary tables.
    private static async Task<string> SessionAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT pg_catalog.concat_ws('; ', session_user, current_user,
                (SELECT pg_catalog.string_agg(s.name || '=' || s.setting, ', ' ORDER BY s.name)
                    FROM pg_catalog.pg_settings s WHERE s.source = 'session'),
                pg_catalog.current_setting('{LedgerDatabase.Setting}', true),
                (SELECT pg_catalog.string_agg(c.relname, ', ' ORDER BY c.relname)
                    FROM pg_catalog.pg_class c WHERE c.relnamespace = pg_catalog.pg_my_temp_schema()))
            """,
            connection
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }

    private static void MapAudit(ModelBuilder modelBuilder)
    {
        modelBuilder
            .Entity<LedgerAudit>()
            .ToTable("ledger_audit", "workspace")
            .Property(row => row.TenantKey)
            .HasColumnName("tenant_key");
        modelBuilder.Entity<LedgerAudit>().WithRlsPolicy(nameof(LedgerAudit.TenantKey));
        modelBuilder.HasRlsSetting(LedgerDatabase.Setting);
    }

    // As a profiler wraps the connection of a driver.
    private sealed class WrappingConnection(DbConnection inner) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;

        public override string DataSource => inner.DataSource;

        public override string ServerVersion => inner.ServerVersion;

        public override ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) =>
            inner.ChangeDatabase(databaseName);

        public override void Close() => inner.Close();

        public override void Open() => inner.Open();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            inner.BeginTransaction(isolationLevel);

        protected override DbCommand CreateDbCommand() => inner.CreateCommand();
    }

    private sealed class TenantInConstructor : DbContext
    {
        public TenantInConstructor(
            DbContextOptions<TenantInConstructor> options,
            ITenantContextAccessor tenancy
        )
            : base(options) => tenancy.Current.RequireTenant();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            MapAudit(modelBuilder);
    }

    private sealed class TenantInOnConfiguring(
        DbContextOptions<TenantInOnConfiguring> options,
        ITenantContextAccessor tenancy
    ) : DbContext(options)
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            tenancy.Current.RequireTenant();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            MapAudit(modelBuilder);
    }

    // PostgreSQL takes 63 bytes.
    private sealed class TooLongSchema(DbContextOptions<TooLongSchema> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            MapAudit(modelBuilder);
            modelBuilder.Entity<LedgerAudit>().ToTable("ledger_audit", new string('s', 64));
        }
    }

    private sealed class NothingSelected(DbContextOptions<NothingSelected> options)
        : DbContext(options);
}
