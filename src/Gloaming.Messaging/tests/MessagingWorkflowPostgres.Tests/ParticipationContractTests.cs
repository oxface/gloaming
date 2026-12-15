using System.Transactions;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static Gloaming.Messaging.WorkflowPostgres.Tests.WorkflowProof;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

// The transaction requirement, pin, latch and stored-read contracts workflows take from the
// shared staged-participation API (ADR 0047, step 4), through the save coordinator. The test
// context registers the workflow guard before the outbox and inbox guards, so the workflow
// guard judges a save first.
public sealed class ParticipationContractTests(PostgreSqlFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedOperationRejectsLaterOperationsAndSavesInTheSameTransaction(
        bool asynchronous
    )
    {
        string connection = await Database(fixture);
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var runner = Runner(db, methods);
            await runner.StartAsync(key, new("workspace"), Token);

            // A second turn for the same instance fails before it stages anything.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                runner.StartAsync(key, new("workspace"), Token)
            );

            Assert.Equal(
                "Dispose failed or replaced workflow operation state.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        runner.StartAsync(new(Guid.NewGuid()), new("other"), Token)
                    )
                ).Message
            );
            Assert.Equal(FailedState, await RejectedSave(db, asynchronous));
            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    // The save coordinator faults its own operation after a rejected save, so a later save fails
    // there before the workflow guard runs again; the scope latch behind it is proven in
    // EntityFrameworkCore.Tests.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedSaveRejectsEveryLaterSaveInTheLease(bool asynchronous)
    {
        string connection = await Database(fixture);
        var methods = new WorkspaceMethods();
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, methods).StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
            var route = db
                .ChangeTracker.Entries<OutboxMessageRecord>()
                .Single()
                .Property(row => row.RouteKey);
            string original = route.CurrentValue;
            route.CurrentValue = "other";
            Assert.Equal(
                "The outgoing workflow request was changed.",
                await RejectedSave(db, asynchronous)
            );

            // Restoring the proposal doesn't recover the lease.
            route.CurrentValue = original;
            Assert.Equal(Discarded, await RejectedSave(db, asynchronous));
            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFirstOperationPinsItsTransactionForLaterOperations(bool staged)
    {
        string connection = await Database(fixture);
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        if (!staged)
            await Start(connection, methods, key);

        await using var db = Context(connection);
        var runner = Runner(db, methods);
        await using (var original = await db.Database.BeginTransactionAsync(Token))
        {
            // Stages a new process, or is an equal restart that stages nothing.
            await runner.StartAsync(key, new("workspace"), Token);
            await db.SaveChangesAsync(Token);
            await original.CommitAsync(Token);
        }

        await using var replacement = await db.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            "Save workflow proposals in their original native transaction.",
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    runner.StartAsync(new(Guid.NewGuid()), new("other"), Token)
                )
            ).Message
        );
        Assert.Equal(FailedState, await RejectedSave(db, asynchronous: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveRechecksTheAmbientTransactionRule(bool asynchronous)
    {
        string connection = await Database(fixture);
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, new WorkspaceMethods())
                .StartAsync(new(Guid.NewGuid()), new("workspace"), Token);

            // Npgsql would also refuse to enlist the open connection, but only after the guard.
            using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                Assert.Equal(Requirement, await RejectedSave(db, asynchronous));

            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheStoredCheckComparesGeneratedRequestColumns(bool asynchronous)
    {
        string connection = await Database(fixture);
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, new WorkspaceMethods())
                .StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
            await db.SaveChangesAsync(Token);

            // Only a write outside the workflow can change a generated column after the save.
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE operations.outgoing SET available_at = available_at + interval '1 minute'",
                Token
            );
            // The request row is also an enqueued outbox row, so both guards' stored reads reject
            // the change; the workflow guard runs first.
            Assert.Equal(
                "An unchanged workflow participant must already match stored values in the original transaction.",
                await RejectedSave(db, asynchronous)
            );
            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    // EF's wrapper stays current when its native transaction ends underneath it. The requirement
    // rejects that transaction at staging and at save. A staging failure latches the scope, which
    // the next save reports; a rejected save faults the save coordinator, which rejects the next
    // save before any guard runs.
    [Theory]
    [MemberData(nameof(NativeEndings))]
    public async Task ANativelyEndedTransactionIsRejectedAndLatches(string ending, string step)
    {
        string connection = await Database(fixture);
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var runner = Runner(db, new WorkspaceMethods());
            if (step != "stage")
                await runner.StartAsync(new(Guid.NewGuid()), new("workspace"), Token);

            var native = tx.GetDbTransaction();
            switch (ending)
            {
                case "commit":
                    await native.CommitAsync(Token);
                    break;
                case "rollback":
                    await native.RollbackAsync(Token);
                    break;
                default:
                    await native.DisposeAsync();
                    break;
            }

            Assert.Equal(
                Requirement,
                step == "stage"
                    ? (
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            runner.StartAsync(new(Guid.NewGuid()), new("other"), Token)
                        )
                    ).Message
                    : await RejectedSave(db, asynchronous: step == "save-async")
            );
            Assert.Equal(
                step == "stage" ? FailedState : Discarded,
                await RejectedSave(db, asynchronous: true)
            );
        }

        await AssertNothingStored(connection);
    }

    public static TheoryData<string, string> NativeEndings()
    {
        TheoryData<string, string> cases = [];
        foreach (string ending in new[] { "commit", "rollback", "dispose" })
        foreach (string step in new[] { "stage", "save", "save-async" })
            cases.Add(ending, step);

        return cases;
    }

    private static async Task AssertNothingStored(string connection)
    {
        await using var observer = Context(connection);
        Assert.Equal(0, await observer.Set<WorkflowInstanceRecord>().CountAsync(Token));
        Assert.Equal(0, await observer.Set<OutboxMessageRecord>().CountAsync(Token));
    }
}
