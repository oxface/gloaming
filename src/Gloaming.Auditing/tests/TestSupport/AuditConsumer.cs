using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.TestSupport;

// An ordinary tenantless EF consumer with its own business table and custom audit mapping. It
// installs the save coordinator with the audit registration; no module layout, Ownership,
// Events, Messaging, host or runtime initializer is needed. The JSON mapping is the consumer's
// per database: jsonb on PostgreSQL, text through a value converter on SQL Server and SQLite.
public sealed class AuditDatabase(DbContextOptions<AuditDatabase> options, TestDatabase provider)
    : DbContext(options)
{
    public static AuditDatabase Open(TestDatabase provider, string connection) =>
        new(AuditConsumer.Coordinated<AuditDatabase>(provider, connection), provider);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.ConfigureAudit("operations", "accepted_log");
        provider.MapJson(audit.Property(row => row.Details));
        audit.Property(row => row.Id).HasColumnName("audit_id");
        var business = modelBuilder.Entity<BusinessRow>();
        business.ToTable("documents", "operations", table =>
            table.HasCheckConstraint("nonempty_name", $"{provider.Quote("Name")} <> ''")
        );
        business.HasKey(row => row.Id);
        business.Property(row => row.Id).ValueGeneratedNever();
    }
}

public sealed class BusinessRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}

public sealed class BareDatabase(DbContextOptions<BareDatabase> options) : DbContext(options);

// A consumer that maps columns of its own onto the provided record: two its code assigns and one
// the database fills in at insert.
public sealed class ExtendedAuditDatabase(
    DbContextOptions<ExtendedAuditDatabase> options,
    TestDatabase provider
) : DbContext(options)
{
    public const string Note = "Note";
    public const string ObservedAt = "ObservedAt";

    public static ExtendedAuditDatabase Open(TestDatabase provider, string connection) =>
        new(AuditConsumer.Coordinated<ExtendedAuditDatabase>(provider, connection), provider);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.ConfigureAudit("operations", "extended_log");
        provider.MapJson(audit.Property(row => row.Details));
        audit.Property<string>(Note).HasColumnName("note");
        audit.Property<DateTimeOffset>(ObservedAt).HasColumnName("observed_at");
        audit
            .Property<DateTimeOffset>("RecordedAt")
            .HasColumnName("recorded_at")
            .HasDefaultValueSql(provider.CurrentTimeSql);
        var business = modelBuilder.Entity<BusinessRow>();
        business.ToTable("extended_documents", "operations");
        business.HasKey(row => row.Id);
        business.Property(row => row.Id).ValueGeneratedNever();
    }
}

public sealed class AlternateAuditDatabase(
    DbContextOptions<AlternateAuditDatabase> options,
    TestDatabase provider
) : DbContext(options)
{
    public static AlternateAuditDatabase Open(TestDatabase provider, string connection) =>
        new(AuditConsumer.Coordinated<AlternateAuditDatabase>(provider, connection), provider);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.ConfigureAudit("operations", "accepted_log");
        provider.MapJson(audit.Property(row => row.Details));
        audit.Property(row => row.Id).HasColumnName("audit_id");
    }
}

public static class AuditConsumer
{
    // The audit guard resolves no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddAuditValidation<AuditDatabase>()
        .AddAuditValidation<ExtendedAuditDatabase>()
        .AddAuditValidation<AlternateAuditDatabase>()
        .BuildServiceProvider();

    // Each context gets its own options, and so its own save coordinator.
    public static DbContextOptions<TContext> Coordinated<TContext>(
        TestDatabase provider,
        string connection
    )
        where TContext : DbContext =>
        provider
            .Use(new DbContextOptionsBuilder<TContext>(), connection)
            .ConfigureGloamingCapabilities<TContext>(Capabilities)
            .Options;

    public static AuditEntry Entry(
        Guid? id = null,
        ActorContext? attribution = null,
        string? subjectKey = "document:9",
        string? reasonCode = null,
        DateTimeOffset? occurredAt = null,
        JsonElement? details = null
    ) =>
        new(
            id ?? Guid.NewGuid(),
            occurredAt ?? new DateTimeOffset(2026, 10, 9, 10, 30, 0, TimeSpan.FromHours(3)),
            attribution ?? new ActorContext(Actor.Human(new ActorId("person:7"))),
            "documents",
            "document.changed",
            "document",
            subjectKey,
            "accepted",
            2,
            details ?? JsonSerializer.SerializeToElement(new { Version = 4 }),
            reasonCode: reasonCode
        );

    // Parsed with a larger depth limit than the retained readers use, as a producer may allow.
    public static JsonElement NestedArrays(int depth)
    {
        using var document = JsonDocument.Parse(
            new string('[', depth) + new string(']', depth),
            new JsonDocumentOptions { MaxDepth = 128 }
        );
        return document.RootElement.Clone();
    }

    // PostgreSQL renders {"text": "x…x"} as the text plus 12 bytes of punctuation and name.
    public static JsonElement CanonicalBytes(int bytes) =>
        JsonSerializer.SerializeToElement(new { text = new string('x', bytes - 12) });

    // Rewrites one stored audit's details behind EF, as another writer could. Only fixed
    // identifiers and the harness's literal are composed into the statement.
    public static Task<int> ReplaceStoredDetailsAsync(
        DbContext database,
        TestDatabase provider,
        string table,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        string sql =
            $"UPDATE {provider.Table("operations", table)} SET details = {provider.JsonObjectSql("Version", 5)} WHERE audit_id = {{0}}";
        return database.Database.ExecuteSqlRawAsync(sql, [id], cancellationToken);
    }

    // Replaces only a staged row's stored time, inside the caller's transaction.
    public static Task<int> ReplaceStoredTimeAsync(
        DbContext database,
        TestDatabase provider,
        string table,
        Guid id,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken
    )
    {
        string sql =
            $"UPDATE {provider.Table("operations", table)} SET occurred_at = {{0}} WHERE audit_id = {{1}}";
        return database.Database.ExecuteSqlRawAsync(sql, [occurredAt, id], cancellationToken);
    }
}
