using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.ContextCompositionTests;

// One operation of a tenant on the records, in a transaction of a login that the deployed policies
// restrict. The application admits `partition` to the save guard of the partitioned records, so that
// guard can't notice that the partition isn't the tenant.
internal sealed class TenantRecords : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    private TenantRecords(string connection, string tenant, string partition)
    {
        var services = new ServiceCollection();
        services.AddTenantContext();
        services.AddDbContextFactory<TenantRecordsDatabase>(
            options => options.UseNpgsql(connection).AddInterceptors(Statements),
            ServiceLifetime.Scoped
        );
        services.AddPostgresTenantRls<TenantRecordsDatabase>();
        services.AddAuditSaveGuard<TenantRecordsDatabase>();
        services.AddPartitionedRecordsSaveGuard<TenantRecordsDatabase>(_ => partition);
        services.AddConversationTranscript<TenantRecordsDatabase>();
        services.AddScoped<EfAudit<TenantRecordsDatabase>>();
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        _scope = _provider.CreateAsyncScope();
        _scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new(tenant)));
    }

    internal SentStatements Statements { get; } = new();

    internal TenantRecordsDatabase Database => Get<TenantRecordsDatabase>();

    internal T Get<T>()
        where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    internal static async Task<TenantRecords> BeginAsync(
        string connection,
        string tenant,
        string partition,
        CancellationToken token
    )
    {
        var operation = new TenantRecords(connection, tenant, partition);
        await operation.Database.Database.BeginTransactionAsync(token);
        return operation;
    }

    // Returns the connection string of the restricted login.
    internal static async Task<string> DeployAsync(
        PostgreSqlFixture postgres,
        CancellationToken token
    )
    {
        string admin = await postgres.CreateDatabaseAsync(token);
        string login = "tenant_records_" + Guid.NewGuid().ToString("N");
        await using var owner = new TenantRecordsDatabase(
            new DbContextOptionsBuilder<TenantRecordsDatabase>().UseNpgsql(admin).Options
        );
        await owner.Database.EnsureCreatedAsync(token);
        await TenantRls.ApplyAsync(owner, token);
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync(token);
        await using var roles = new NpgsqlCommand(
            $"""
            CREATE ROLE {login} LOGIN PASSWORD '{login}' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {TenantRecordsDatabase.Schema} TO {login};
            GRANT SELECT, INSERT, UPDATE, DELETE
                ON ALL TABLES IN SCHEMA {TenantRecordsDatabase.Schema} TO {login};
            """,
            connection
        );
        await roles.ExecuteNonQueryAsync(token);
        return new NpgsqlConnectionStringBuilder(admin)
        {
            Username = login,
            Password = login,
        }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}
