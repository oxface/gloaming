using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

internal sealed class DeploymentDatabase(DbContextOptions<DeploymentDatabase> options, SaveCut cut)
    : DbContext(options)
{
    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (cut.PauseAfterSave)
        {
            // Test cut after the handler's save, before the step marks the delivery processed and
            // the step's caller commits.
            Console.WriteLine("TURN_SAVED_BEFORE_COMMIT");
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return result;
    }
}
