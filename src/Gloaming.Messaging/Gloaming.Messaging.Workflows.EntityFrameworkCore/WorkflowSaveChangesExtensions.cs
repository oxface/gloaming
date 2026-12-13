using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

/// <summary>Mandatory native SaveChanges integration for runner-owned workflow proposals.</summary>
public static class WorkflowSaveChangesExtensions
{
    /// <summary>
    /// Reject altered proposals and verify native stored values for unchanged process/request proposals;
    /// this validation can perform synchronous key reads. A rejected save, like a failed workflow
    /// operation, fails every later save in the context lease.
    /// </summary>
    public static void ValidateWorkflowChanges(this DbContext database)
    {
        ArgumentNullException.ThrowIfNull(database);

        WorkflowScope.For(database).Validate(database);
    }

    internal static Task ValidateWorkflowChangesAsync(
        DbContext database,
        CancellationToken cancellationToken
    ) => WorkflowScope.For(database).ValidateAsync(database, cancellationToken);
}
