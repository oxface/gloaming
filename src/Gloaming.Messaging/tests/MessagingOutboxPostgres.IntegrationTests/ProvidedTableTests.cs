using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class ProvidedTableTests
{
    private const string Outbox =
        "Keep the OutboxMessageRecord table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresOutbox maps; a context may only add indexes, check constraints, annotations and tenant ownership of TenantKey.";
    private const string Occurrences =
        "Keep the DueIntentRecord table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresDueIntents maps; a context may only add indexes, check constraints and annotations.";

    [Theory]
    [InlineData("converter")]
    [InlineData("shadow-property")]
    [InlineData("database-time-generation")]
    [InlineData("route-length")]
    [InlineData("counter-default")]
    [InlineData("view")]
    [InlineData("split")]
    [InlineData("pending-index")]
    [InlineData("retention-index")]
    [InlineData("check-constraint")]
    [InlineData("nullable-route")]
    [InlineData("pre-convention-length")]
    [InlineData("shared-table")]
    [InlineData("concurrent-route")]
    public void OutboxMappingDriftFailsBeforeAnyConnection(string fault)
    {
        using var database = Faulty(fault);
        Assert.Equal(
            Outbox,
            Assert
                .Throws<InvalidOperationException>(() =>
                    RegisteredDispatcher.Create(
                        database,
                        new RecordingPublisher(),
                        new(TimeSpan.FromSeconds(1), TimeSpan.Zero)
                    )
                )
                .Message
        );
    }

    [Theory]
    [InlineData("occurrence-name-length")]
    [InlineData("occurrence-check-constraint")]
    [InlineData("occurrence-pending-index")]
    [InlineData("occurrence-required-tenant")]
    public void OccurrenceMappingDriftFailsBeforeAnyConnection(string fault)
    {
        using var database = Faulty(fault);
        Assert.Equal(
            Occurrences,
            Assert
                .Throws<InvalidOperationException>(() =>
                    new PostgresDueIntents<FaultyDatabase>(database)
                )
                .Message
        );
    }

    [Theory]
    [InlineData("none")]
    [InlineData("added-index")]
    [InlineData("renamed-retention-index")]
    [InlineData("added-check-constraint")]
    [InlineData("annotation")]
    [InlineData("required-concurrent-tenant")]
    [InlineData("outbox-query-filter")]
    public void ContextAdditionsKeepTheProvidedTables(string addition)
    {
        using var database = Faulty(addition);
        _ = RegisteredDispatcher.Create(
            database,
            new RecordingPublisher(),
            new(TimeSpan.FromSeconds(1), TimeSpan.Zero)
        );
        _ = new EfOutbox<FaultyDatabase>(database);
        _ = new PostgresDueIntents<FaultyDatabase>(database);
    }

    [Fact]
    public void ExtensionPackagesNameTheirConfigurationInTheFailure()
    {
        using var database = Faulty("route-length");
        Assert.Equal(
            "Keep the OutboxMessageRecord table, key, columns, foreign keys, indexes and check constraints that ConfigureExtensionOutbox maps; a context may only add indexes, check constraints and annotations.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    PostgresProvidedTable.RequireMapping<OutboxMessageRecord>(
                        database,
                        "ConfigureExtensionOutbox",
                        model => model.ConfigurePostgresOutbox("fixed", "outbox")
                    )
                )
                .Message
        );
    }

    [Fact]
    public void TenantOwnershipPassesOnlyWhereTheCallerNamesTheTenantProperty()
    {
        using var database = Faulty("required-concurrent-tenant");
        PostgresProvidedTable.RequireMapping<OutboxMessageRecord>(
            database,
            "ConfigureExtensionOutbox",
            model => model.ConfigurePostgresOutbox("fixed", "outbox"),
            nameof(OutboxMessageRecord.TenantKey)
        );

        // The passing check above is remembered for its tenant property only.
        Assert.Throws<InvalidOperationException>(() =>
            PostgresProvidedTable.RequireMapping<OutboxMessageRecord>(
                database,
                "ConfigureExtensionOutbox",
                model => model.ConfigurePostgresOutbox("fixed", "outbox")
            )
        );
    }

    [Fact]
    public void ARecordTheContextDoesNotMapFails()
    {
        using var database = Faulty("none");
        Assert.Equal(
            "Keep the RecurringIntentRecord table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresRecurrence maps; a context may only add indexes, check constraints and annotations.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    PostgresProvidedTable.RequireMapping<RecurringIntentRecord>(
                        database,
                        nameof(PostgresRecurrenceConfiguration.ConfigurePostgresRecurrence),
                        model => model.ConfigurePostgresRecurrence("fixed")
                    )
                )
                .Message
        );
    }

    [Fact]
    public void AConfigurationThatDoesNotMapTheRecordIsRejected()
    {
        using var database = Faulty("none");
        Assert.Equal(
            "configure",
            Assert
                .Throws<ArgumentException>(() =>
                    PostgresProvidedTable.RequireMapping<OutboxMessageRecord>(
                        database,
                        "ConfigureNothing",
                        _ => { }
                    )
                )
                .ParamName
        );
    }

    private static FaultyDatabase Faulty(string fault) =>
        new(
            new DbContextOptionsBuilder<FaultyDatabase>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .ReplaceService<IModelCacheKeyFactory, FaultyModelKey>()
                .Options,
            fault
        );

    private sealed class FaultyDatabase(DbContextOptions<FaultyDatabase> options, string fault)
        : DbContext(options)
    {
        internal string Fault => fault;

        protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
        {
            if (fault == "pre-convention-length")
                configuration.Properties<string>().HaveMaxLength(200);
        }

        protected override void OnModelCreating(ModelBuilder model)
        {
            var outbox = model.ConfigurePostgresOutbox("fixed", "outbox");
            var occurrences = model.ConfigurePostgresDueIntents("fixed");
            switch (fault)
            {
                case "converter":
                    outbox.Property(row => row.MessageName).HasConversion(v => v, v => v);
                    break;
                case "shared-table":
                    model.Entity<OutboxNote>(note =>
                    {
                        note.ToTable("outbox", "fixed");
                        note.HasKey(row => row.MessageId);
                        note.Property(row => row.MessageId).HasColumnName("message_id");
                        note.HasOne<OutboxMessageRecord>()
                            .WithOne()
                            .HasForeignKey<OutboxNote>(row => row.MessageId);
                    });
                    break;
                case "shadow-property":
                    outbox.Property<string>("Extra");
                    break;
                case "database-time-generation":
                    outbox.Property(row => row.QueuedAt).ValueGeneratedNever();
                    break;
                case "route-length":
                    outbox.Property(row => row.RouteKey).HasMaxLength(64);
                    break;
                case "counter-default":
                    outbox.Property(row => row.Revision).HasDefaultValue(1L);
                    break;
                case "view":
                    outbox.ToView("outbox_view", "fixed");
                    break;
                case "split":
                    outbox.SplitToTable("outbox_trace", "fixed", table =>
                        table.Property(row => row.TraceState)
                    );
                    break;
                case "pending-index":
                    outbox
                        .HasIndex(row => new
                        {
                            row.AvailableAt,
                            row.LeaseUntil,
                            row.MessageId,
                        })
                        .HasFilter(null);
                    break;
                case "retention-index":
                    outbox
                        .HasIndex(row => new
                        {
                            row.RouteKey,
                            row.DispatchedAt,
                            row.MessageId,
                        })
                        .HasFilter(null);
                    break;
                case "check-constraint":
                    outbox.Metadata.RemoveCheckConstraint("ck_outbox_attempts");
                    break;
                case "nullable-route":
                    outbox.Property(row => row.RouteKey).IsRequired(false);
                    break;
                case "concurrent-route":
                    outbox.Property(row => row.RouteKey).IsConcurrencyToken();
                    break;
                case "occurrence-required-tenant":
                    occurrences.Property(row => row.TenantKey).IsRequired().IsConcurrencyToken();
                    break;
                case "occurrence-name-length":
                    occurrences.Property(row => row.MessageName).HasMaxLength(64);
                    break;
                case "occurrence-check-constraint":
                    occurrences.ToTable(table =>
                        table.HasCheckConstraint("ck_due_intent_state", "state > 0")
                    );
                    break;
                case "occurrence-pending-index":
                    occurrences
                        .HasIndex(row => new
                        {
                            row.ScopeKey,
                            row.DueAt,
                            row.ScheduleId,
                            row.OccurrenceId,
                        })
                        .HasFilter(null);
                    break;
                case "added-index":
                    outbox.HasIndex(row => new { row.RouteKey, row.DispatchedAt });
                    break;
                case "renamed-retention-index":
                    outbox
                        .HasIndex(row => new
                        {
                            row.RouteKey,
                            row.DispatchedAt,
                            row.MessageId,
                        })
                        .HasDatabaseName("ix_outbox_completed_retention");
                    break;
                case "added-check-constraint":
                    outbox.ToTable(table =>
                        table.HasCheckConstraint("ck_outbox_route", "length(destination) > 0")
                    );
                    break;
                case "annotation":
                    outbox.HasAnnotation("Consumer:Note", "retained");
                    break;
                case "required-concurrent-tenant":
                    outbox.Property(row => row.TenantKey).IsRequired().IsConcurrencyToken();
                    break;
                case "outbox-query-filter":
                    outbox.HasQueryFilter(row => row.TenantKey != "hidden");
                    break;
            }
        }
    }

    private sealed class OutboxNote
    {
        public Guid MessageId { get; set; }

        public string Note { get; set; } = "";
    }

    private sealed class FaultyModelKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((FaultyDatabase)context).Fault, designTime);
    }
}
