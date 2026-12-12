using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// Executable lane consumer. The tenant context owns the accounts table, its migrations and its
// policies, and declares the lane's exempt role. The lane context maps the same table without
// ownership, excludes it from migrations and connects with a separate login that inherits the
// exempt role. The ordinary runtime login is not a member of that role.
internal sealed class AccountsDatabase(
    DbContextOptions<AccountsDatabase> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    internal const string Setting = "consumer.tenant_id";
    internal const string LaneRole = "accounts_lane";
    internal static readonly Guid Alpha = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");
    internal static readonly Guid Beta = Guid.Parse("0b1d6c1e-5c49-4f43-9b47-2a8f1f7e2c10");
    internal static readonly Guid AlphaAccount = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    internal static readonly Guid BetaAccount = Guid.Parse("b0000000-0000-0000-0000-00000000000b");

    internal Guid RequiredTenant => Guid.Parse(tenancy.Current.RequireTenant().Value);
    internal DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var accounts = Account.Map(modelBuilder);
        accounts
            .HasTenantOwnership(row => row.TenantId, () => RequiredTenant, "TenantScope")
            .WithRls(Setting, exemptRoles: [LaneRole]);
    }
}

// The lane: no HasTenantOwnership, no WithRls or WithRlsPolicy, and no migrations of its own.
internal sealed class AccountsLane(DbContextOptions<AccountsLane> options) : DbContext(options)
{
    internal DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        Account.Map(modelBuilder).ToTable(table => table.ExcludeFromMigrations());
}

internal sealed class Account
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";

    internal static Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Account> Map(
        ModelBuilder modelBuilder
    )
    {
        var accounts = modelBuilder.Entity<Account>();
        accounts.ToTable("accounts", "workspace");
        accounts.HasKey(row => row.Id);
        accounts.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        accounts.Property(row => row.TenantId).HasColumnName("tenant_id");
        accounts.Property(row => row.Name).HasColumnName("name");
        return accounts;
    }
}

// The proof database plus the lane's role and login. Roles are cluster-wide, so the lane role
// has a fixed name that the cached model declares; tests in one class run one at a time and
// each disposal drops it.
internal sealed class LaneProof : IAsyncDisposable
{
    private LaneProof(ProofDatabase database, string lane)
    {
        Database = database;
        Lane = lane;
    }

    internal ProofDatabase Database { get; }

    // Connection string of the lane login, a member of the exempt role with INHERIT.
    internal string Lane { get; }
    internal string LaneLogin => new NpgsqlConnectionStringBuilder(Lane).Username!;
    internal string Runtime => Database.Runtime;
    internal string Role => Database.Role;

    internal static async Task<LaneProof> CreateAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    )
    {
        var database = await ProofDatabase.CreateAsync(
            postgres,
            ProvisionAsync,
            "workspace.accounts",
            token
        );
        string login = database.Role + "_lane";
        string password = Guid.NewGuid().ToString("N");
        try
        {
            await database.AdminSqlAsync(
                $"""
                CREATE ROLE "{login}" LOGIN PASSWORD '{password}'
                    NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE INHERIT;
                GRANT {AccountsDatabase.LaneRole} TO "{login}";
                """,
                token
            );
        }
        catch
        {
            await DropAsync(database, []);
            throw;
        }

        return new(
            database,
            new NpgsqlConnectionStringBuilder(database.Runtime)
            {
                Username = login,
                Password = password,
            }.ConnectionString
        );
    }

    // Provisioning lane: the admin creates the exempt role, table and policies and grants the
    // lane role only data privileges.
    private static async Task ProvisionAsync(ProofDatabase proof, CancellationToken token)
    {
        await proof.AdminSqlAsync(
            $"""
            DROP ROLE IF EXISTS {AccountsDatabase.LaneRole};
            CREATE ROLE {AccountsDatabase.LaneRole} NOLOGIN;
            """,
            token
        );
        await using (
            var database = new AccountsDatabase(
                new DbContextOptionsBuilder<AccountsDatabase>().UseNpgsql(proof.Admin).Options,
                new TenantContextAccessor()
            )
        )
            await database.Database.EnsureCreatedAsync(token);

        await proof.AdminSqlAsync(
            $"""
            INSERT INTO workspace.accounts (id, tenant_id, name) VALUES
                ('{AccountsDatabase.AlphaAccount}', '{AccountsDatabase.Alpha}', 'Alpha'),
                ('{AccountsDatabase.BetaAccount}', '{AccountsDatabase.Beta}', 'Beta');
            GRANT USAGE ON SCHEMA workspace TO {AccountsDatabase.LaneRole};
            GRANT SELECT, INSERT, UPDATE, DELETE ON workspace.accounts
                TO {AccountsDatabase.LaneRole};
            """,
            token
        );
        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        migration.EnableTenantRowSecurity(
            "accounts",
            "tenant_id",
            AccountsDatabase.Setting,
            "workspace",
            TenantColumnType.Uuid,
            exemptRoles: [AccountsDatabase.LaneRole]
        );
        await proof.ApplyAsync(migration, token);
    }

    internal async Task<string> AdminNamesAsync(CancellationToken token) =>
        await Database.AdminScalarAsync<string>(
            "SELECT string_agg(name, ',' ORDER BY name) FROM workspace.accounts",
            token
        );

    public async ValueTask DisposeAsync()
    {
        await using (var lane = new NpgsqlConnection(Lane))
            NpgsqlConnection.ClearPool(lane);

        await DropAsync(Database, [LaneLogin]);
    }

    // The database goes first, so the roles hold no privileges when they are dropped.
    private static async Task DropAsync(ProofDatabase database, string[] logins)
    {
        var settings = new NpgsqlConnectionStringBuilder(database.Admin) { Database = "postgres" };
        await database.DisposeAsync();
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        using var identifiers = new NpgsqlCommandBuilder();
        foreach (string role in (string[])[.. logins, AccountsDatabase.LaneRole])
        {
            await using var drop = new NpgsqlCommand(
                $"DROP ROLE IF EXISTS {identifiers.QuoteIdentifier(role)}",
                connection
            );
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

// One operation scope of the tenant context with the ordinary runtime login.
internal sealed class AccountsOperation : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    internal AccountsDatabase Database { get; }

    internal AccountsOperation(string connection, Guid tenant)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRowSecurity<AccountsDatabase>();
        services.AddTenantOwnershipValidation<AccountsDatabase, Guid>(context =>
            context.RequiredTenant
        );
        services.AddDbContext<AccountsDatabase>(
            (provider, options) =>
                options
                    .UseNpgsql(connection)
                    .UseRls<AccountsDatabase>(provider, RlsScope.TransactionOrConnection)
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<TenantContextAccessor>()
            .Initialize(TenantContext.ForTenant(new(tenant.ToString("D"))));
        Database = _scope.ServiceProvider.GetRequiredService<AccountsDatabase>();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}

// One operation scope of a lane context. The consumer binds the connection; a null context
// leaves tenancy uninitialized.
internal sealed class LaneOperation<TLane> : IAsyncDisposable
    where TLane : DbContext
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    // Resolved on first use, so a failure building the options surfaces here.
    internal TLane Database => _scope.ServiceProvider.GetRequiredService<TLane>();

    internal LaneOperation(
        Action<IServiceProvider, DbContextOptionsBuilder> configure,
        TenantContext? context = null,
        bool registerTenantRls = false
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresRowSecurityLane<TLane>();
        services.AddPostgresRowSecurityLane<TLane>(); // Idempotent registration.
        if (registerTenantRls)
            services.AddPostgresTenantRowSecurity<TLane>();

        services.AddDbContext<TLane>(configure);
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        if (context is not null)
            _scope.ServiceProvider.GetRequiredService<TenantContextAccessor>().Initialize(context);
    }

    internal static LaneOperation<TLane> Create(
        string connection,
        TenantContext? context,
        string role = AccountsDatabase.LaneRole
    ) =>
        new(
            (provider, options) =>
            {
                options.UseNpgsql(connection).UseRlsLane<TLane>(provider, role);
                options.UseRlsLane<TLane>(provider, role); // Idempotent installation.
            },
            context
        );

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
