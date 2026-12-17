using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

public sealed class MappingTests
{
    private const string Drift =
        "Keep the WorkflowInstanceRecord table, key, columns, foreign keys, indexes and check constraints that ConfigureWorkflows maps; a context may only add indexes, check constraints, annotations and tenant ownership of TenantKey.";

    // The outbox is bound to its table, not to the context's model, so it never sees model drift.
    private static readonly StorageTable OutboxTable = new("fixed", "outbox");

    [Theory]
    [InlineData("operations-conversion")]
    [InlineData("replacement-conversion")]
    [InlineData("input-conversion")]
    [InlineData("state-conversion")]
    [InlineData("operations-column-type")]
    [InlineData("state-column-type")]
    [InlineData("continuation-length")]
    [InlineData("nullable-pending-command")]
    [InlineData("shadow-property")]
    [InlineData("view")]
    [InlineData("split")]
    [InlineData("key")]
    [InlineData("version-token")]
    [InlineData("tenant-token")]
    public void WorkflowMappingDriftFailsAtRunnerConstruction(string fault)
    {
        using var database = Faulty(fault);
        var outbox = new PostgresOutbox<FaultyDatabase>(OutboxTable);
        var definition = new WorkspaceMethods().Define();
        Assert.Equal(
            Drift,
            Assert
                .Throws<InvalidOperationException>(() =>
                    new EfWorkflow<FaultyDatabase, SetupWorkspace, WorkspaceState>(
                        database,
                        outbox,
                        definition
                    )
                )
                .Message
        );
    }

    [Theory]
    [InlineData("none")]
    [InlineData("json-column-type")]
    [InlineData("added-index")]
    [InlineData("annotation")]
    [InlineData("required-tenant")]
    public void ContextAdditionsKeepTheWorkflowTable(string addition)
    {
        using var database = Faulty(addition);
        _ = new EfWorkflow<FaultyDatabase, SetupWorkspace, WorkspaceState>(
            database,
            new PostgresOutbox<FaultyDatabase>(OutboxTable),
            new WorkspaceMethods().Define()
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

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigureWorkflows(
                "fixed",
                "processes",
                fault == "json-column-type" ? "json" : "jsonb"
            );
            var row = model.Entity<WorkflowInstanceRecord>();
            switch (fault)
            {
                case "operations-conversion":
                    row.Property(value => value.Operations).HasConversion((ValueConverter?)null);
                    break;
                case "replacement-conversion":
                    // Same stored text, but the native reader stops at 64 levels (ADR 0034).
                    row.Property(value => value.Operations)
                        .HasConversion(
                            value => value.GetRawText(),
                            text => JsonElement.Parse(text, default)
                        );
                    break;
                case "input-conversion":
                    // The provider's own JsonElement mapping, which only Npgsql has.
                    row.Property(value => value.InitialInput).HasConversion((ValueConverter?)null);
                    break;
                case "state-conversion":
                    row.Property(value => value.State)
                        .HasConversion(
                            value => value.GetRawText(),
                            text => JsonElement.Parse(text, default)
                        );
                    break;
                case "operations-column-type":
                    row.Property(value => value.Operations).HasColumnType("json");
                    break;
                case "state-column-type":
                    row.Property(value => value.State).HasColumnType("json");
                    break;
                case "continuation-length":
                    row.Property(value => value.ContinuationName).HasMaxLength(512);
                    break;
                case "nullable-pending-command":
                    row.Property(value => value.PendingCommandId).IsRequired();
                    break;
                case "shadow-property":
                    row.Property<string>("Extra");
                    break;
                case "view":
                    row.ToView("processes_view", "fixed");
                    break;
                case "split":
                    row.SplitToTable("process_state", "fixed", table =>
                        table.Property(value => value.State)
                    );
                    break;
                case "key":
                    row.HasKey(value => value.Id);
                    break;
                case "version-token":
                    row.Property(value => value.Version).IsConcurrencyToken(false);
                    break;
                case "tenant-token":
                    row.Property(value => value.TenantKey).IsConcurrencyToken(false);
                    break;
                case "added-index":
                    row.HasIndex(value => new { value.Status, value.PendingCommandId });
                    break;
                case "annotation":
                    row.HasAnnotation("Consumer:Note", "retained");
                    break;
                case "required-tenant":
                    row.Property(value => value.TenantKey).IsRequired();
                    break;
            }
        }
    }

    private sealed class FaultyModelKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((FaultyDatabase)context).Fault, designTime);
    }
}
