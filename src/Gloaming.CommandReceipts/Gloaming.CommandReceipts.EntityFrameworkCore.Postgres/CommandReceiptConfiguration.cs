using System.Text;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;

/// <summary>Explicit model, registration and native saving integration; never starts workers or commits.</summary>
public static class CommandReceiptConfiguration
{
    internal const string Capability = "command-receipts.postgres.v1";

    /// <summary>Maps the provided record at a consumer-selected schema/table. Scope column naming and native ownership/RLS remain composable.</summary>
    public static EntityTypeBuilder<CommandReceiptRecord> ConfigureCommandReceipts(
        this ModelBuilder model,
        string schema,
        string table = "command_receipts"
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(table, nameof(table));

        model.RequireGloamingCapability(Capability, nameof(AddPostgresCommandReceipts));
        var row = model.Entity<CommandReceiptRecord>();
        row.HasAnnotation(Capability, true);
        row.ToTable(table, schema, mapping =>
            mapping.HasCheckConstraint("ck_command_receipt_format", "format_version > 0")
        );
        row.HasKey(value => new
        {
            value.ScopeKey,
            value.Operation,
            value.OperationId,
        });
        row.Property(value => value.ScopeKey)
            .HasColumnName("scope_key")
            .HasMaxLength(256)
            .UseCollation("C");
        row.Property(value => value.Operation)
            .HasColumnName("operation")
            .HasMaxLength(128)
            .UseCollation("C");
        row.Property(value => value.OperationId)
            .HasColumnName("operation_id")
            .ValueGeneratedNever();
        row.Property(value => value.FormatVersion).HasColumnName("format_version");
        row.Property(value => value.Input).HasColumnName("input").HasColumnType("text");
        row.Property(value => value.Result).HasColumnName("result").HasColumnType("text");
        return row;
    }

    /// <summary>Registers a context-typed store and required save validation. Install ConfigureGloamingCapabilities on that scoped context.</summary>
    public static IServiceCollection AddPostgresCommandReceipts<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<PostgresCommandReceipts<TContext>>();
        return services.TryAddGloamingCapability<TContext>(
            Capability,
            CapabilityPhase.Validate,
            (_, database) => database.ValidateCommandReceiptChanges(),
            (_, database, cancellationToken) =>
                ReceiptScope.For(database).ValidateAsync(database, cancellationToken)
        );
    }

    /// <summary>Alternative synchronous save validation, including a native key read for an unchanged retained proposal; call before both sync and async saves.</summary>
    public static void ValidateCommandReceiptChanges(this DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        ReceiptScope.For(database).Validate(database);
    }

    internal static void ValidateIdentifier(string identifier, string paramName)
    {
        ArgumentNullException.ThrowIfNull(identifier, paramName);

        if (
            string.IsNullOrWhiteSpace(identifier)
            || identifier.Contains('\0', StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(identifier) > 63
        )
            throw new ArgumentException(
                "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.",
                paramName
            );
    }
}
