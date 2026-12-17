using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

/// <summary>Native EF mapping for a module-owned workflow table.</summary>
public static class WorkflowModelBuilderExtensions
{
    /// <summary>
    /// Configure provided records. The input, state and ledger columns hold JSON text in the
    /// explicit column type, such as <c>jsonb</c>, <c>nvarchar(max)</c> or <c>TEXT</c>.
    /// </summary>
    public static ModelBuilder ConfigureWorkflows(
        this ModelBuilder model,
        string schema,
        string tableName,
        string jsonColumnType
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonColumnType);

        model.RequireGloamingCapability(
            "workflows",
            nameof(WorkflowCapabilityRegistration.AddWorkflowValidation)
        );
        var row = model.Entity<WorkflowInstanceRecord>();
        row.ToTable(tableName, schema);
        row.HasKey(value => new { value.WorkflowType, value.Id });
        row.Property(value => value.WorkflowType).HasMaxLength(256);
        row.Property(value => value.Id).ValueGeneratedNever();
        row.Property(value => value.TenantKey).HasMaxLength(256).IsConcurrencyToken();
        row.Property(value => value.Version).IsConcurrencyToken().ValueGeneratedNever();
        row.Property(value => value.ContinuationName).HasMaxLength(256);
        row.Property(value => value.InitialInput)
            .HasColumnType(jsonColumnType)
            .HasConversion(new WorkflowDocument());
        row.Property(value => value.State)
            .HasColumnType(jsonColumnType)
            .HasConversion(new WorkflowDocument());
        // Keep the same native JSON column/representation while bypassing a provider's
        // default 64-level JsonElement codec for the technical ledger's wrappers. The converter
        // has its own type, so the mapping check rejects any other ledger reader.
        row.Property(value => value.Operations)
            .HasColumnType(jsonColumnType)
            .HasConversion(new WorkflowLedger.Converter());
        return model;
    }
}
