using Gloaming.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

/// <summary>Native EF mapping for a module-owned workflow table.</summary>
public static class WorkflowModelBuilderExtensions
{
    private const int Waiting = (int)WorkflowStatus.Waiting;
    private const int Completed = (int)WorkflowStatus.Completed;
    private const int AwaitingInput = (int)WorkflowStatus.AwaitingInput;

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

        var row = model.Entity<WorkflowInstanceRecord>();
        // Unquoted lower-case column names, so the same text is valid on every database.
        row.ToTable(tableName, schema, table =>
        {
            table.HasCheckConstraint(
                $"ck_{tableName}_pending_command",
                $"(status = {Waiting} AND pending_command_id IS NOT NULL) OR (status <> {Waiting} AND pending_command_id IS NULL)"
            );
            table.HasCheckConstraint(
                $"ck_{tableName}_continuation",
                $"(status = {Completed} AND continuation_name IS NULL) OR (status IN ({Waiting}, {AwaitingInput}) AND continuation_name IS NOT NULL)"
            );
        });
        row.HasKey(value => new { value.WorkflowType, value.Id });
        row.Property(value => value.WorkflowType).HasColumnName("workflow_type").HasMaxLength(256);
        row.Property(value => value.Id).HasColumnName("id").ValueGeneratedNever();
        row.Property(value => value.TenantKey)
            .HasColumnName("tenant_key")
            .HasMaxLength(256)
            .IsConcurrencyToken();
        row.Property(value => value.DefinitionVersion).HasColumnName("definition_version");
        row.Property(value => value.Version)
            .HasColumnName("version")
            .IsConcurrencyToken()
            .ValueGeneratedNever();
        row.Property(value => value.Status).HasColumnName("status");
        row.Property(value => value.ContinuationName)
            .HasColumnName("continuation_name")
            .HasMaxLength(256);
        row.Property(value => value.PendingCommandId).HasColumnName("pending_command_id");
        row.Property(value => value.InitialInput)
            .HasColumnName("initial_input")
            .HasColumnType(jsonColumnType)
            .HasConversion(new WorkflowDocument(JsonAdmission.MaximumDepth));
        row.Property(value => value.State)
            .HasColumnName("state")
            .HasColumnType(jsonColumnType)
            .HasConversion(new WorkflowDocument(JsonAdmission.MaximumDepth));
        // Keep the same native JSON column/representation while bypassing a provider's
        // default 64-level JsonElement codec for the technical ledger's wrappers.
        row.Property(value => value.Operations)
            .HasColumnName("operations")
            .HasColumnType(jsonColumnType)
            .HasConversion(new WorkflowDocument(JsonAdmission.MaximumDepth + 3));
        return model;
    }
}
