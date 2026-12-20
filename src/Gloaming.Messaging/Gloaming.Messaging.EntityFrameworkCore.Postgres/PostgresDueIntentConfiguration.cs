using System.Text;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

/// <summary>Explicit occurrence mapping and native save integration. No clock, worker or transaction is installed.</summary>
public static class PostgresDueIntentConfiguration
{
    internal const string Capability = "due-intents.postgres.v1";

    /// <summary>Maps the fixed provided model. A module outbox and consumer-owned migrations are also required.</summary>
    /// <remarks>Do not declare query filters on the returned builder: operations and save validation reject them. Use PostgreSQL row-level security to restrict occurrences.</remarks>
    public static EntityTypeBuilder<DueIntentRecord> ConfigurePostgresDueIntents(
        this ModelBuilder model,
        string schema,
        string table = "due_intents"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        model.RequireGloamingCapability(Capability, nameof(AddPostgresDueIntents));
        var row = model.Entity<DueIntentRecord>();
        row.HasAnnotation(Capability, true);
        row.ToTable(table, schema, mapping =>
        {
            mapping.HasCheckConstraint("ck_due_intent_state", "state IN (1, 2, 3)");
            mapping.HasCheckConstraint("ck_due_intent_schema", "schema_version > 0");
        });
        row.HasKey(value => new
        {
            value.ScopeKey,
            value.ScheduleId,
            value.OccurrenceId,
        });
        row.Property(value => value.ScopeKey)
            .HasColumnName("scope_key")
            .HasMaxLength(256)
            .UseCollation("C");
        row.Property(value => value.ScheduleId).HasColumnName("schedule_id").ValueGeneratedNever();
        row.Property(value => value.OccurrenceId)
            .HasColumnName("occurrence_id")
            .ValueGeneratedNever();
        row.Property(value => value.DueAt)
            .HasColumnName("due_at")
            .HasColumnType("timestamp with time zone")
            .HasPrecision(6);
        row.Property(value => value.State)
            .HasColumnName("state")
            .HasColumnType("integer")
            .IsConcurrencyToken();
        row.Property(value => value.MessageId).HasColumnName("message_id").ValueGeneratedNever();
        row.Property(value => value.RouteKey).HasColumnName("destination");
        row.Property(value => value.MessageName).HasColumnName("message_name");
        row.Property(value => value.SchemaVersion).HasColumnName("schema_version");
        row.Property(value => value.Payload).HasColumnName("payload").HasColumnType("jsonb");
        row.Property(value => value.TenantKey).HasColumnName("tenant_key");
        row.Property(value => value.CorrelationId).HasColumnName("correlation_id");
        row.Property(value => value.CausationId).HasColumnName("causation_id");
        row.Property(value => value.TraceParent).HasColumnName("trace_parent");
        row.Property(value => value.TraceState).HasColumnName("trace_state");
        row.HasIndex(value => value.MessageId).IsUnique();
        row.HasIndex(value => new
            {
                value.ScopeKey,
                value.DueAt,
                value.ScheduleId,
                value.OccurrenceId,
            })
            .HasFilter("state = 1");
        return row;
    }

    /// <summary>Registers typed operations and required due-intent validation; install ConfigureGloamingCapabilities on the scoped context.</summary>
    public static IServiceCollection AddPostgresDueIntents<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<PostgresDueIntents<TContext>>();
        return services.TryAddGloamingCapability<TContext, DueIntentGuard<TContext>>();
    }

    private sealed class DueIntentGuard<TContext> : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => Capability;

        public CapabilityPhase Phase => CapabilityPhase.Validate;

        public void Run(TContext context) => DueIntentScope.For(context).Validate(context);

        public Task RunAsync(TContext context, CancellationToken cancellationToken) =>
            DueIntentScope.For(context).ValidateAsync(context, cancellationToken);
    }

    // Operations splice the delimited table name into an EF format string, where a brace would
    // be read as a format item.
    internal static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.AsSpan().IndexOfAny('\0', '{', '}') >= 0
            || Encoding.UTF8.GetByteCount(identifier) > 63
        )
            throw new ArgumentException(
                "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL, '{' or '}' character.",
                paramName
            );
    }
}
