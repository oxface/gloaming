using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Postgres;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.ContextCompositionTests;

// The PostgreSQL inbox processor on a tenant (UseRls) context. EF begins the step's transaction,
// so UseRls sets the operation's tenant before the processor reads a delivery, and the setting has
// to survive the step's own savepoint. The policies are the ones ApplyAsync deploys from the
// context's model, and the login holds the processor grants of docs/inbox-recovery.md.
public sealed class RlsContextProcessingTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProcessingStep_UnderUseRls_CompletesOnlyItsTenantsDelivery()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);

        Assert.Equal(InboxProcessingResult.Processed, await inbox.ProcessNextAsync("alpha", Token));
        Assert.Equal(InboxProcessingResult.NoWork, await inbox.ProcessNextAsync("alpha", Token));

        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Equal(["alpha"], await inbox.TenantsAsync("note", Token));
        Assert.Equal(["alpha"], await inbox.TenantsAsync("outbox", Token));
    }

    // The loop of the store README's "Tenancy and row security" section, one tenant after the other.
    [Fact]
    public async Task Deliveries_OfTwoTenantsInALoopUnderUseRls_AreProcessedOnlyUnderTheirOwnTenant()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);

        Assert.Equal(
            [InboxProcessingResult.Processed, InboxProcessingResult.NoWork],
            await inbox.ProcessUntilNoWorkAsync("alpha", Token)
        );
        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );

        Assert.Equal(
            [InboxProcessingResult.Processed, InboxProcessingResult.NoWork],
            await inbox.ProcessUntilNoWorkAsync("beta", Token)
        );
        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", true, 0, 1)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Equal(["alpha", "beta"], await inbox.TenantsAsync("note", Token));
        Assert.Equal(["alpha", "beta"], await inbox.TenantsAsync("outbox", Token));
    }

    [Fact]
    public async Task StagedRow_OfADeliveryThatFailsInTheLoopUnderUseRls_IsNotStored()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);
        await inbox.AddDeliveryAsync("alpha", Token);
        inbox.Handling.NextUnsavedFailure = new IOException("failed with its note staged");

        Assert.Equal(
            [
                InboxProcessingResult.FailureRecorded,
                InboxProcessingResult.Processed,
                InboxProcessingResult.NoWork,
            ],
            await inbox.ProcessUntilNoWorkAsync("alpha", Token)
        );

        bool[] stored = await inbox.NoteDeliveriesProcessedAsync(Token);
        Assert.Equal([true], stored);
    }

    [Fact]
    public async Task HandlerFailure_UnderUseRls_RollsBackItsWritesAndIsRecordedForItsTenant()
    {
        var failure = new IOException("handler failed after its writes");
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token, failure);

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await inbox.ProcessNextAsync("alpha", Token)
        );
        Assert.Equal(InboxProcessingResult.NoWork, await inbox.ProcessNextAsync("alpha", Token));

        Assert.Same(failure, Assert.Single(inbox.Handling.Failures));
        Assert.Equal(
            [new("alpha", false, 1, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Empty(await inbox.TenantsAsync("note", Token));
        Assert.Empty(await inbox.TenantsAsync("outbox", Token));
    }

    [Fact]
    public async Task ProcessingStep_UnderUseRlsWithoutATenant_IsRejectedAndLeavesEveryDelivery()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);

        await Assert.ThrowsAsync<TenantRequiredException>(() =>
            inbox.ProcessNextAsync(tenant: null, Token)
        );

        Assert.Equal(
            [new("alpha", false, 0, 0), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
    }
}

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
        Handling = new(failure);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Handling);
        services.AddScoped<TenantContextAccessor>();
        services.AddScoped<ITenantContextAccessor>(provider =>
            provider.GetRequiredService<TenantContextAccessor>()
        );
        services.AddPostgresTenantRowSecurity<TenantInboxDatabase>();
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
        await TenantRowSecurityInventory.ApplyAsync(owner, token);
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
    internal async Task<InboxProcessingResult> ProcessNextAsync(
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
            .ProcessNextAsync(
                transaction.Transaction,
                "render",
                services.GetRequiredKeyedService<IInboxHandler<TenantInboxDatabase>>("render"),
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
        do results.Add(await ProcessNextAsync(tenant, token));
        while (results[^1] != InboxProcessingResult.NoWork);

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

internal sealed record StoredDelivery(
    string TenantKey,
    bool Processed,
    long FailureCount,
    long Revision
);

// What the handler throws after its writes, if anything, and what the processor reported.
internal sealed class NoteHandling(Exception? failure)
{
    internal Exception? Failure { get; } = failure;
    internal List<Exception> Failures { get; } = [];

    // Thrown by the next delivery only, while its note is staged and not yet saved.
    internal Exception? NextUnsavedFailure { get; set; }
}

internal sealed class RecordingFailurePolicy(NoteHandling handling)
    : IInboxFailurePolicy<TenantInboxDatabase>
{
    public FailureDecision Decide(InboxFailure failure)
    {
        handling.Failures.Add(failure.Exception);
        return new FailureDecision.RetryAfter(TimeSpan.FromSeconds(30), "temporary");
    }
}

internal sealed class NoteHandler(
    TenantInboxDatabase database,
    IOutbox<TenantInboxDatabase> outbox,
    NoteHandling handling
) : EfInboxHandler<TenantInboxDatabase>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        Database.Add(new Note { Id = message.MessageId, TenantKey = message.TenantKey! });
        await outbox.EnqueueAsync(
            transaction,
            new(Guid.NewGuid(), "replies", "handled", 1, message.Payload, message.TenantKey),
            cancellationToken
        );
        if (handling.NextUnsavedFailure is { } unsaved)
        {
            handling.NextUnsavedFailure = null;
            throw unsaved;
        }

        if (handling.Failure is not { } failure)
            return;

        await Database.SaveChangesAsync(cancellationToken);
        throw failure;
    }
}

internal sealed class Note
{
    public Guid Id { get; set; }
    public string TenantKey { get; set; } = "";
}

// The tenant column of a Messaging table, mapped only so that the model selects its policy.
internal abstract class MessageTenant
{
    public Guid MessageId { get; set; }
    public string? TenantKey { get; set; }
}

internal sealed class InboxTenant : MessageTenant;

internal sealed class OutboxTenant : MessageTenant;

internal sealed class TenantInboxDatabase(DbContextOptions<TenantInboxDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasRlsSetting(TenantInbox.Setting);
        var note = modelBuilder.Entity<Note>();
        note.ToTable("note", "receiver");
        note.Property(row => row.Id).HasColumnName("id");
        note.Property(row => row.TenantKey).HasColumnName("tenant_key");
        note.WithRlsPolicy(nameof(Note.TenantKey));
        MapTenant(modelBuilder.Entity<InboxTenant>(), TenantInbox.Inbox);
        MapTenant(modelBuilder.Entity<OutboxTenant>(), TenantInbox.Outbox);
    }

    private static void MapTenant<TRow>(EntityTypeBuilder<TRow> row, StorageTable table)
        where TRow : MessageTenant
    {
        row.ToTable(table.Name, table.Schema, mapped => mapped.ExcludeFromMigrations());
        row.HasKey(message => message.MessageId);
        row.Property(message => message.MessageId).HasColumnName("message_id");
        row.Property(message => message.TenantKey).HasColumnName("tenant_key");
        row.WithRlsPolicy(nameof(MessageTenant.TenantKey));
    }
}
