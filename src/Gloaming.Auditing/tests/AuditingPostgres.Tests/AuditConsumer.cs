using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.Postgres.Tests;

// An ordinary tenantless EF consumer with its own business table and custom audit mapping. It
// installs the save coordinator with the audit registration; no module layout, Ownership,
// Events, Messaging, host or runtime initializer is needed.
internal sealed class AuditDatabase(DbContextOptions<AuditDatabase> options) : DbContext(options)
{
    internal static AuditDatabase Open(string connection) =>
        new(AuditConsumer.Coordinated<AuditDatabase>(connection));

    protected override void OnModelCreating(ModelBuilder model)
    {
        var audit = model.ConfigureAudit("operations", "accepted_log");
        audit.Property(row => row.Details).HasColumnType("jsonb");
        audit.Property(row => row.Id).HasColumnName("audit_id");
        var business = model.Entity<BusinessRow>();
        business.ToTable("documents", "operations", table =>
            table.HasCheckConstraint("nonempty_name", "\"Name\" <> ''")
        );
        business.HasKey(row => row.Id);
        business.Property(row => row.Id).ValueGeneratedNever();
    }
}

internal sealed class BusinessRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}

internal sealed class BareDatabase(DbContextOptions<BareDatabase> options) : DbContext(options);

// A consumer that maps columns of its own onto the provided record: two its code assigns and one
// the database fills in at insert.
internal sealed class ExtendedAuditDatabase(DbContextOptions<ExtendedAuditDatabase> options)
    : DbContext(options)
{
    internal const string Note = "Note";
    internal const string ObservedAt = "ObservedAt";

    internal static ExtendedAuditDatabase Open(string connection) =>
        new(AuditConsumer.Coordinated<ExtendedAuditDatabase>(connection));

    protected override void OnModelCreating(ModelBuilder model)
    {
        var audit = model.ConfigureAudit("operations", "extended_log");
        audit.Property(row => row.Details).HasColumnType("jsonb");
        audit.Property<string>(Note).HasColumnName("note");
        audit.Property<DateTimeOffset>(ObservedAt).HasColumnName("observed_at");
        audit
            .Property<DateTimeOffset>("RecordedAt")
            .HasColumnName("recorded_at")
            .HasDefaultValueSql("clock_timestamp()");
        var business = model.Entity<BusinessRow>();
        business.ToTable("extended_documents", "operations");
        business.HasKey(row => row.Id);
        business.Property(row => row.Id).ValueGeneratedNever();
    }
}

internal sealed class AlternateAuditDatabase(DbContextOptions<AlternateAuditDatabase> options)
    : DbContext(options)
{
    internal static AlternateAuditDatabase Open(string connection) =>
        new(AuditConsumer.Coordinated<AlternateAuditDatabase>(connection));

    protected override void OnModelCreating(ModelBuilder model)
    {
        var audit = model.ConfigureAudit("operations", "accepted_log");
        audit.Property(row => row.Details).HasColumnType("jsonb");
        audit.Property(row => row.Id).HasColumnName("audit_id");
    }
}

internal static class AuditConsumer
{
    // The audit guard resolves no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddAuditValidation<AuditDatabase>()
        .AddAuditValidation<ExtendedAuditDatabase>()
        .AddAuditValidation<AlternateAuditDatabase>()
        .BuildServiceProvider();

    // Each context gets its own options, and so its own save coordinator.
    internal static DbContextOptions<TContext> Coordinated<TContext>(string connection)
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(connection)
            .ConfigureGloamingCapabilities<TContext>(Capabilities)
            .Options;

    internal static AuditEntry Entry(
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
    internal static JsonElement NestedArrays(int depth)
    {
        using var document = JsonDocument.Parse(
            new string('[', depth) + new string(']', depth),
            new JsonDocumentOptions { MaxDepth = 128 }
        );
        return document.RootElement.Clone();
    }

    // PostgreSQL renders {"text": "x…x"} as the text plus 12 bytes of punctuation and name.
    internal static JsonElement CanonicalBytes(int bytes) =>
        JsonSerializer.SerializeToElement(new { text = new string('x', bytes - 12) });
}
