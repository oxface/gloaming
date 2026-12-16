using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using static Gloaming.Messaging.WorkflowPostgres.Tests.WorkflowProof;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

// Diagnostic of what a real composition scans, not a budget: the save coordinator adds one full
// change-detection pass, and the workflow guard calls DetectChanges itself, so a save on this
// context scans twice even with automatic detection off. The outbox and inbox stage nothing.
public sealed class ChangeDetectionTests(PostgreSqlFixture fixture)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkflowSave_ScansOnceInTheCoordinatorAndOnceInTheGuard(bool synchronous)
    {
        var connection = await Database(fixture);
        await using var db = Context(connection);
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await Runner(db, new WorkspaceMethods())
            .StartAsync(new(Guid.NewGuid()), new("workspace"), Token);

        int scans = 0;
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
        Assert.Equal(2, scans);
    }
}
