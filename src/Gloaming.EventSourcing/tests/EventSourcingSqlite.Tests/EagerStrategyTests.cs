using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// An execution strategy of the application's own that repeats whatever it sees. EF's strategies leave a
// CommitNotConfirmedException alone, and this one would not.
public sealed class EagerStrategyTests(SqliteFixture sqlite)
    : RegenerationProof(new SqliteDatabase(sqlite))
{
    [Theory]
    [InlineData(FaultPoint.NotCommitted)]
    [InlineData(FaultPoint.Committed)]
    public async Task UnconfirmedCommit_UnderAStrategyThatRepeatsEveryFailure_IsNotRepeated(
        FaultPoint point
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        var faults = new TransactionFaults(point, Provider.TransientFailure);
        await using var container = Eager(connection, faults);

        await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container).RegenerateAsync(id, new(), Token)
        );

        Assert.Single(faults.Begun);
        Assert.Equal(1, faults.Commits);
    }

    // The control: the same strategy does repeat what fails before the commit.
    [Fact]
    public async Task FailureBeforeTheCommit_UnderAStrategyThatRepeatsEveryFailure_IsRepeated()
    {
        var (connection, id) = await SeedAsync(Provider);
        var faults = new TransactionFaults(FaultPoint.Saved, () => new IOException("refused"));
        await using var container = Eager(connection, faults);

        var result = await Executor(container).RegenerateAsync(id, new(), Token);

        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(2, faults.Begun.Count);
    }

    private ServiceProvider Eager(string connection, TransactionFaults faults)
    {
        var services = Services(connection, faults);
        services.ConfigureDbContext<LedgerDatabase>(options =>
            options.UseSqlite(provider =>
                provider.ExecutionStrategy(dependencies => new EveryFailure(dependencies))
            )
        );

        return services.BuildServiceProvider();
    }

    private sealed class EveryFailure(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => true;
    }
}
