using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The consumer's own context with one business table. The workflow, outbox and inbox tables come
// from the storage package's DDL and are not mapped.
public sealed class WorkflowDatabase(DbContextOptions<WorkflowDatabase> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Note>().ToTable("notes", "operations");
}
