using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.StorageVerification;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.StorageCompositionTests;

// One module registers an outbox and tenant row security, and the one call verifies both. Row
// security exists on PostgreSQL only, so this is not a shared body.
public sealed class RowSecurityStorageTests(PostgreSqlFixture postgres)
{
    private const string Outbox = "outbox table public.sales_outbox";
    private const string Orders = "public.orders";
    private static readonly string RowSecurity = $"tenant row security of {typeof(SalesDatabase)}";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutboxAndRowSecurity_RegisteredUnderOneStoreKey_AreVerifiedByTheOneCall()
    {
        var (_, runtime) = await DeployAsync();
        await using var connection = await OpenAsync(runtime);
        await using var services = Provider();

        Assert.Equal(
            [Outbox, RowSecurity],
            await services.VerifyGloamingStorageAsync<SalesDatabase>(connection, Token)
        );
    }

    [Fact]
    public async Task DroppedColumnAndDroppedPolicy_OfOneStoreKey_FailTheOneCallInOneException()
    {
        var (owner, runtime) = await DeployAsync();
        await ExecuteAsync(
            owner,
            $"""
            ALTER TABLE public.sales_outbox DROP COLUMN trace_state;
            DROP POLICY gloaming_tenant ON {Orders};
            """
        );
        await using var connection = await OpenAsync(runtime);
        await using var services = Provider();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<SalesDatabase>(connection, Token)
        );

        string[] lines = failure.Message.Split("\n- ")[1..];
        Assert.Equal(2, lines.Length);
        Assert.StartsWith($"{Outbox}: column trace_state ", lines[0], StringComparison.Ordinal);
        Assert.StartsWith($"{RowSecurity}: {Orders}: ", lines[1], StringComparison.Ordinal);
    }

    // The migration login creates the tables and deploys the policy; the runtime login gets only
    // data privileges.
    private async Task<(string Owner, string Runtime)> DeployAsync()
    {
        string owner = await postgres.CreateDatabaseAsync(Token);
        string role = "sales_runtime_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(owner, PostgresMessagingSchema.CreateOutboxTableSql(SalesOutbox));
        await using (
            var sales = new SalesDatabase(
                new DbContextOptionsBuilder<SalesDatabase>().UseNpgsql(owner).Options
            )
        )
        {
            await ExecuteAsync(owner, sales.Database.GenerateCreateScript());
            await TenantRowSecurityInventory.ApplyAsync(sales, Token);
        }

        await ExecuteAsync(
            owner,
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{role}';
            GRANT SELECT, INSERT, UPDATE, DELETE ON {Orders}, public.sales_outbox TO {role};
            """
        );
        return (
            owner,
            new NpgsqlConnectionStringBuilder(owner)
            {
                Username = role,
                Password = role,
            }.ConnectionString
        );
    }

    private static StorageTable SalesOutbox => new("public", "sales_outbox");

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddDbContext<SalesDatabase>(options => options.UseNpgsql());
        services.AddPostgresTenantRowSecurity<SalesDatabase>();
        services.AddPostgresOutbox<SalesDatabase>(SalesOutbox);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = await OpenAsync(connectionString);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private sealed class SalesDatabase(DbContextOptions<SalesDatabase> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasRlsSetting("app.tenant_key");
            modelBuilder
                .Entity<Order>()
                .ToTable("orders", "public")
                .WithRlsPolicy(nameof(Order.TenantKey));
        }
    }

    private sealed class Order
    {
        public Guid Id { get; set; }

        public string TenantKey { get; set; } = "";
    }
}
