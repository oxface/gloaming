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

public static class AuditConsumer
{
    // The audit guard resolves no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddAuditValidation<AuditDatabase>()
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

    // {"text":"x…x"}: exactly the given number of UTF-8 bytes of JSON text, at least 11.
    public static JsonElement Sized(int bytes) =>
        JsonSerializer.SerializeToElement(new { text = new string('x', bytes - 11) });
}
