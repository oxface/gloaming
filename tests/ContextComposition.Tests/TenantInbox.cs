using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.ContextCompositionTests;

// One delivery for each tenant, beta's due first, and a restricted login whose context uses UseRls.
internal sealed class TenantInbox : IAsyncDisposable
{
    internal const string Setting = "consumer.tenant_key";
    internal static readonly StorageTable Inbox = new("receiver", "inbox");
    internal static readonly StorageTable Outbox = new("receiver", "outbox");

    private readonly string _admin;
    private readonly ServiceProvider _provider;

    private TenantInbox(string admin, string runtime, Exception? failure)
    {
        _admin = admin;
        Runtime = runtime;
        Handling = new(failure);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Handling);
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRls<TenantInboxDatabase>();
        services.AddDbContext<TenantInboxDatabase>(options => options.UseNpgsql(runtime));
        services.AddPostgresOutbox<TenantInboxDatabase>(Outbox);
        services.AddPostgresInboxProcessor<TenantInboxDatabase>(Inbox, TimeSpan.FromSeconds(30));
        services.AddInboxFailurePolicy<TenantInboxDatabase, RecordingFailurePolicy>();
        services.AddInboxHandler<TenantInboxDatabase, NoteHandler>("render");
        services.AddScoped<
            IInboxTransactionSource<TenantInboxDatabase>,
            EfInboxTransactionSource<TenantInboxDatabase>
        >();
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    internal NoteHandling Handling { get; }

    // Connects with the restricted login.
    internal string Runtime { get; }

    internal static async Task<TenantInbox> CreateAsync(
        PostgreSqlFixture postgres,
        CancellationToken token,
        Exception? failure = null
    )
    {
        string admin = await postgres.CreateDatabaseAsync(token);
        string role = "cc_processor_" + Guid.NewGuid().ToString("N");
        await using var owner = new TenantInboxDatabase(
            new DbContextOptionsBuilder<TenantInboxDatabase>().UseNpgsql(admin).Options
        );
        await owner.Database.EnsureCreatedAsync(token);
        await SqlAsync(
            admin,
            $"""
            {PostgresMessagingSchema.CreateInboxTableSql(Inbox)}
            {PostgresMessagingSchema.CreateOutboxTableSql(Outbox)}
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA receiver TO "{role}";
            GRANT SELECT, UPDATE(processed_at, available_at, revision, failure_count, failures_since_redrive,
                last_failed_at, last_failure_code, dead_lettered_at) ON receiver.inbox TO "{role}";
            GRANT INSERT ON receiver.outbox, receiver.note TO "{role}";
            """,
            token
        );
        await TenantRls.ApplyAsync(owner, token);
        await ReceiveAsync(admin, "beta", token);
        await ReceiveAsync(admin, "alpha", token);
        string runtime = new NpgsqlConnectionStringBuilder(admin)
        {
            Username = role,
            Password = "proof",
        }.ConnectionString;
        return new(admin, runtime, failure);
    }

    // One processing step in a scope of its own, tenantless when tenant is null.
    internal async Task<InboxProcessingResult> ProcessOneAsync(
        string? tenant,
        CancellationToken token
    )
    {
        await using var scope = _provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services
            .GetRequiredService<TenantContextAccessor>()
            .Initialize(
                tenant is null ? TenantContext.Tenantless() : TenantContext.ForTenant(new(tenant))
            );
        await using var transaction = await services
            .GetRequiredService<IInboxTransactionSource<TenantInboxDatabase>>()
            .BeginAsync(token);
        var result = await services
            .GetRequiredService<IInboxProcessor<TenantInboxDatabase>>()
            .ProcessAsync(
                transaction.Transaction,
                "render",
                services.GetRequiredKeyedService<IInboxHandler<TenantInboxDatabase>>("render"),
                batchSize: 1,
                token
            );
        await transaction.CommitAsync();
        return result;
    }

    // Steps for one tenant, each in a new scope, until the tenant has no more work.
    internal async Task<InboxProcessingResult[]> ProcessUntilNoWorkAsync(
        string tenant,
        CancellationToken token
    )
    {
        var results = new List<InboxProcessingResult>();
        do results.Add(await ProcessOneAsync(tenant, token));
        while (results[^1] != new InboxProcessingResult(0, 0));

        return [.. results];
    }

    internal async Task<StoredDelivery[]> DeliveriesAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "SELECT tenant_key, processed_at IS NOT NULL, failure_count, revision FROM receiver.inbox ORDER BY tenant_key",
            connection
        );
        var rows = new List<StoredDelivery>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add(
                new(
                    reader.GetString(0),
                    reader.GetBoolean(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3)
                )
            );

        return [.. rows];
    }

    // The tenant of every row the handler left in one of its tables.
    internal async Task<string[]> TenantsAsync(string table, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            $"SELECT coalesce(array_agg(tenant_key ORDER BY tenant_key), ARRAY[]::text[]) FROM receiver.{table}",
            connection
        );
        return (string[])(await command.ExecuteScalarAsync(token))!;
    }

    internal Task AddDeliveryAsync(string tenant, CancellationToken token) =>
        ReceiveAsync(_admin, tenant, token);

    internal Task AdministerAsync(string sql, CancellationToken token) =>
        SqlAsync(_admin, sql, token);

    // For each stored note, whether the delivery that wrote it is processed.
    internal async Task<bool[]> NoteDeliveriesProcessedAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(array_agg(delivery.processed_at IS NOT NULL), ARRAY[]::boolean[])
            FROM receiver.note JOIN receiver.inbox AS delivery ON delivery.message_id = note.id
            """,
            connection
        );
        return (bool[])(await command.ExecuteScalarAsync(token))!;
    }

    private static async Task ReceiveAsync(string admin, string tenant, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        using var payload = JsonDocument.Parse("""{"value":1}""");
        await new PostgresInbox<TenantInboxDatabase>(Inbox).ReceiveAsync(
            transaction,
            "render",
            new(Guid.NewGuid(), "exports", "exports.render", 1, payload.RootElement, tenant),
            token
        );
        await transaction.CommitAsync(token);
    }

    private static async Task SqlAsync(string connectionString, string sql, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}
