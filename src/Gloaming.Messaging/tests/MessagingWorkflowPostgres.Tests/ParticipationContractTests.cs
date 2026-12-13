using System.Transactions;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.Messaging.WorkflowPostgres.Tests.WorkflowProof;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

// The transaction requirement, pin, latch and stored-read contracts workflows take from the
// shared staged-participation API (ADR 0047, step 4). Cases run with the explicit guard, which
// verifies synchronously, and with the coordinator registration, whose async saves verify with
// async reads.
public sealed class ParticipationContractTests(PostgreSqlFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedOperationRejectsLaterOperationsAndSavesInTheSameTransaction(
        bool coordinated
    )
    {
        string connection = await Database(fixture);
        var methods = new WorkspaceMethods();
        var key = new WorkflowKey(Guid.NewGuid());
        await using (var lease = new Lease(connection, coordinated))
        {
            await using var tx = await lease.Db.Database.BeginTransactionAsync(Token);
            var runner = Runner(lease.Db, methods);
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
            Assert.Equal(FailedState, await lease.RejectedSave());
            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    // Only the explicit guard: the coordinator also faults its own operation after a rejection.
    [Fact]
    public async Task ARejectedSaveRejectsEveryLaterSaveInTheLease()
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
                await RejectedSave(db, asynchronous: false)
            );

            // Restoring the proposal doesn't recover the lease.
            route.CurrentValue = original;
            Assert.Equal(FailedState, await RejectedSave(db, asynchronous: false));
            Assert.Equal(FailedState, await RejectedSave(db, asynchronous: true));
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
    public async Task ASaveRechecksTheAmbientTransactionRule(bool coordinated)
    {
        string connection = await Database(fixture);
        await using (var lease = new Lease(connection, coordinated))
        {
            await using var tx = await lease.Db.Database.BeginTransactionAsync(Token);
            await Runner(lease.Db, new WorkspaceMethods())
                .StartAsync(new(Guid.NewGuid()), new("workspace"), Token);

            // Npgsql would also refuse to enlist the open connection, but only after the guard.
            using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
                Assert.Equal(Requirement, await lease.RejectedSave());

            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheStoredCheckComparesGeneratedRequestColumns(bool coordinated)
    {
        string connection = await Database(fixture);
        await using (var lease = new Lease(connection, coordinated))
        {
            await using var tx = await lease.Db.Database.BeginTransactionAsync(Token);
            await Runner(lease.Db, new WorkspaceMethods())
                .StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
            await lease.Db.SaveChangesAsync(Token);

            // Only a write outside the workflow can change a generated column after the save.
            await lease.Db.Database.ExecuteSqlRawAsync(
                "UPDATE operations.outgoing SET available_at = available_at + interval '1 minute'",
                Token
            );
            // The request row is also an enqueued outbox row, so both guards' stored reads reject
            // the change. The coordinator runs the outbox guard first; the explicit validators run
            // the workflow guard first.
            Assert.Equal(
                coordinated
                    ? "An unchanged outbox participant must already match stored values in the original transaction."
                    : "An unchanged workflow participant must already match stored values in the original transaction.",
                await lease.RejectedSave()
            );
            await tx.RollbackAsync(Token);
        }

        await AssertNothingStored(connection);
    }

    // EF's wrapper stays current when its native transaction ends underneath it. The requirement
    // rejects that transaction at staging and at save, and latches. The explicit validators run
    // the workflow guard first. Where the outbox guard runs first, as in a coordinated save that
    // registers it first, it rejects the same transaction with its own message.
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
            Assert.Equal(FailedState, await RejectedSave(db, asynchronous: true));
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

    // One context lease with explicit validators, or with the coordinator's registrations.
    private sealed class Lease : IAsyncDisposable
    {
        private readonly ServiceProvider? provider;
        private readonly AsyncServiceScope scope;
        private readonly bool coordinated;

        internal Lease(string connection, bool coordinated)
        {
            this.coordinated = coordinated;
            if (!coordinated)
            {
                Db = Context(connection);
                return;
            }

            var services = new ServiceCollection();
            services.AddOutboxValidation<WorkflowDatabase>();
            services.AddInboxValidation<WorkflowDatabase>();
            services.AddWorkflowValidation<WorkflowDatabase>();
            services.AddDbContext<WorkflowDatabase>(
                (resolved, options) =>
                {
                    options.UseNpgsql(connection);
                    options.ConfigureGloamingCapabilities<WorkflowDatabase>(resolved);
                }
            );
            provider = services.BuildServiceProvider();
            scope = provider.CreateAsyncScope();
            Db = scope.ServiceProvider.GetRequiredService<WorkflowDatabase>();
            Db.ManualValidation = false;
        }

        internal WorkflowDatabase Db { get; }

        // A coordinated save is async, so the registration verifies with async reads.
        internal Task<string> RejectedSave() => WorkflowProof.RejectedSave(Db, coordinated);

        public async ValueTask DisposeAsync()
        {
            if (provider is null)
            {
                await Db.DisposeAsync();
                return;
            }

            await scope.DisposeAsync();
            await provider.DisposeAsync();
        }
    }
}
