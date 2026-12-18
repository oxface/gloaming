using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

// The registered capability's guards: they reject altered proposals and verify stored values of
// unchanged process and request proposals, with native reads. A save these guards reject, like a
// failed workflow operation, latches the workflow scope: every later save in the lease fails.
internal static class WorkflowSaveChangesExtensions
{
    internal static void ValidateWorkflowChanges(this DbContext database) =>
        WorkflowScope.For(database).Validate(database);

    internal static Task ValidateWorkflowChangesAsync(
        DbContext database,
        CancellationToken cancellationToken
    ) => WorkflowScope.For(database).ValidateAsync(database, cancellationToken);
}
