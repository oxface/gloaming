using Gloaming.Messaging.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.Messaging.WorkflowBehaviour;

// Diagnostic of what a real composition scans, not a budget. With automatic detection on, the
// save coordinator scans once for the validators and EF once more; the workflow guard adds none.
// With it off nothing scans the tracker: the runner detects only the process row its turn
// changed, so the turn is still saved. The outbox stages nothing: it inserts at once.
public abstract partial class WorkflowBehaviour
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task WorkflowSave_ScansTheTrackerOnlyWithAutomaticDetection(
        bool synchronous,
        bool autoDetect
    )
    {
        var connection = await Database();
        var methods = new WorkspaceMethods();
        var first = await Start(connection, methods, new(Guid.NewGuid()));
        WorkflowSnapshot<WorkspaceState> next;
        int scans = 0;
        await using (var db = Context(connection))
        {
            db.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            next = await Runner(db, methods).HandleReplyAsync(first.Key, Reply(first, true), Token);

            void Record(object? sender, DetectChangesEventArgs args) => scans++;
            db.ChangeTracker.DetectingAllChanges += Record;
            try
            {
                if (synchronous)
                    db.SaveChanges();
                else
                    await db.SaveChangesAsync(Token);
            }
            finally
            {
                db.ChangeTracker.DetectingAllChanges -= Record;
            }

            await tx.CommitAsync(Token);
        }

        Assert.Equal(autoDetect ? 2 : 0, scans);
        Assert.Equal(first.Version + 1, next.Version);
        await using var fresh = Context(connection);
        Assert.Equal(next, await Runner(fresh, methods).ReadAsync(first.Key, Token));
    }
}
