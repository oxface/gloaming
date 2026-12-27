using System.Data.Common;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.EventSourcing.FeedProof;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// What a caller who cancelled receives when the turn's own calls to EF fail: the begin of its
// transaction and its save. The database decides nothing here, so SQLite stands for all of them.
public sealed class ProjectionRunnerCancellationTests(SqliteFixture sqlite)
{
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly SqliteFeedHarness _harness = new(sqlite);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // SqlClient can report a cancelled command as an InvalidOperationException, without a
    // DbException. In an open transaction EF creates a savepoint before the save's command, and it
    // puts its own exception around what the command throws, but not around the savepoint's failure
    // or a refusal of the consumer. So a refusal is inside the cancellation as well.
    [Theory]
    [InlineData("begin")]
    [InlineData("save")]
    [InlineData("save's savepoint")]
    [InlineData("save's command")]
    public async Task Turn_WhoseEfCallFailsAfterTheCallerCancelled_ThrowsTheCallersCancellation(
        string place
    )
    {
        var failure = new InvalidOperationException("Operation cancelled by user.");

        var (caller, thrown) = await ProjectAsync(place, failure, cancel: true);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, Reported(place, cancelled.InnerException));
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("save")]
    [InlineData("save's savepoint")]
    [InlineData("save's command")]
    public async Task Turn_WhoseEfCallFailsWithoutCancellation_ThrowsThatFailure(string place)
    {
        var failure = new InvalidOperationException("refused by the consumer");

        var (_, thrown) = await ProjectAsync(place, failure, cancel: false);

        Assert.Same(failure, Reported(place, thrown));
    }

    private static Exception? Reported(string place, Exception? thrown) =>
        place == "save's command"
            ? Assert.IsType<DbUpdateException>(thrown).InnerException
            : thrown;

    private async Task<(CancellationToken Caller, Exception? Thrown)> ProjectAsync(
        string place,
        Exception failure,
        bool cancel
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failing = new Failing(cancel ? caller : null, failure);
        await using var services = _harness.Services(
            connection,
            place switch
            {
                "begin" => new FailingBegin(failing),
                "save" => new FailingSave(failing),
                "save's savepoint" => new FailingSavepoint(failing),
                _ => new FailingInsert(failing),
            }
        );

        var thrown = await Record.ExceptionAsync(() =>
            _harness
                .Runner(services)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, caller.Token)
        );

        Assert.Equal(0, await _harness.CountAsync(connection, _harness.Table("ledger_view")));
        return (caller.Token, thrown);
    }

    private sealed class Failing(CancellationTokenSource? caller, Exception failure)
    {
        public async Task ThrowAsync()
        {
            if (caller is not null)
                await caller.CancelAsync();
            throw failure;
        }
    }

    private sealed class FailingBegin(Failing failing) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            await failing.ThrowAsync();
            return result;
        }
    }

    private sealed class FailingSave(Failing failing) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await failing.ThrowAsync();
            return result;
        }
    }

    private sealed class FailingSavepoint(Failing failing) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            await failing.ThrowAsync();
            return result;
        }
    }

    // Fails in the place of the driver.
    private sealed class FailingInsert(Failing failing) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.CommandSource == CommandSource.SaveChanges)
                await failing.ThrowAsync();

            return result;
        }
    }
}
