using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.Postgres.Tests;

// An ordinary tenantless EF consumer with its own business table and custom audit mapping.
// No module layout, Ownership, Events, Messaging, host or runtime initializer is needed.
internal sealed class AuditDatabase(
    DbContextOptions<AuditDatabase> options,
    bool useExplicitValidation = true
) : DbContext(options)
{
    internal static AuditDatabase Open(string connection, IServiceProvider? capabilities = null)
    {
        var options = new DbContextOptionsBuilder<AuditDatabase>().UseNpgsql(connection);
        if (capabilities is not null)
            options.ConfigureGloamingCapabilities<AuditDatabase>(capabilities);

        return new(options.Options, useExplicitValidation: capabilities is null);
    }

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

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (useExplicitValidation)
            this.ValidateAuditChanges();

        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        if (useExplicitValidation)
            await this.ValidateAuditChangesAsync(cancellationToken);

        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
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
        new(new DbContextOptionsBuilder<ExtendedAuditDatabase>().UseNpgsql(connection).Options);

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

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        this.ValidateAuditChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        await this.ValidateAuditChangesAsync(cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}

internal sealed class AlternateAuditDatabase(DbContextOptions<AlternateAuditDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        var audit = model.ConfigureAudit("operations", "accepted_log");
        audit.Property(row => row.Details).HasColumnType("jsonb");
        audit.Property(row => row.Id).HasColumnName("audit_id");
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        await this.ValidateAuditChangesAsync(cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}

internal static class AuditConsumer
{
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
