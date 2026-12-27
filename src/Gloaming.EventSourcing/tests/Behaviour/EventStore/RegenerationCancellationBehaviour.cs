using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// What a caller who cancelled receives from an operation that owns its transaction, when the database
// reports the cancelled statement as a failure. Projection turns and activations run the same way.
public abstract class RegenerationCancellationBehaviour(TestDatabase provider)
    : RegenerationProof(provider)
{
    // The exceptions that EF and SqlClient were seen to throw for a cancelled save, query and command.
    [Theory]
    [InlineData("save")]
    [InlineData("query")]
    [InlineData("command")]
    public async Task Regeneration_WhoseStatementIsCancelled_ThrowsTheCallersCancellation(
        string reported
    )
    {
        var statement = new CancelledStatement();
        Exception failure = reported switch
        {
            "save" => new DbUpdateException("The save failed.", statement),
            "query" => new InvalidOperationException(
                "Consider enabling transient error resiliency.",
                new DbUpdateException("The save failed.", statement)
            ),
            _ => statement,
        };

        var (caller, thrown) = await FailedSaveAsync(failure);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    // Consumer code runs in here too, so a failure without a database error stays what it is. The
    // consumer's evolution of the events runs between the rebuild's reads and its save.
    [Fact]
    public async Task Regeneration_FailingWithoutADatabaseErrorAfterCancellation_ThrowsThatFailure()
    {
        var failure = new InvalidOperationException("refused by the consumer");

        var (_, thrown) = await FailedEvolutionAsync(failure);

        Assert.Same(failure, thrown);
    }

    // The consumer's code can end with a token of its own, for example one linked to the caller's.
    [Fact]
    public async Task Regeneration_EndingWithAnotherTokenAfterCancellation_ThrowsTheCallersCancellation()
    {
        var failure = new OperationCanceledException(new CancellationToken(canceled: true));

        var (caller, thrown) = await FailedEvolutionAsync(failure);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    private async Task<(CancellationToken Caller, Exception? Thrown)> FailedEvolutionAsync(
        Exception failure
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var services = Services(connection);
        services.AddScoped<IAggregateRebuilder<Ledger>>(scope => new RefusingRebuilder(
            scope.GetRequiredService<LedgerDatabase>(),
            caller,
            failure
        ));
        await using var container = services.BuildServiceProvider();

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container).RegenerateAsync(id, new(), cancellationToken: caller.Token)
        );

        await AssertCommittedAsync(Provider, connection, id);
        return (caller.Token, thrown);
    }

    [Fact]
    public async Task Regeneration_WhoseCommitFailsAfterCancellation_ThrowsCommitNotConfirmed()
    {
        var (connection, id) = await SeedAsync(Provider);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var container = Services(connection, new FailingCommit(caller))
            .BuildServiceProvider();

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container).RegenerateAsync(id, new(), cancellationToken: caller.Token)
        );

        Assert.IsType<CancelledStatement>(uncertain.InnerException);
    }

    private async Task<(CancellationToken Caller, Exception? Thrown)> FailedSaveAsync(
        Exception failure
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateSql(Provider, """{"Amount":99}"""));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation)
        {
            BeforeSave = async () =>
            {
                await caller.CancelAsync();
                throw failure;
            },
        };
        await using var container = Services(connection, native).BuildServiceProvider();

        var thrown = await Record.ExceptionAsync(() =>
            Executor(container).RegenerateAsync(id, new(), cancellationToken: caller.Token)
        );

        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(Provider, connection, id, 99);
        return (caller.Token, thrown);
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    private sealed class RefusingRebuilder(
        LedgerDatabase database,
        CancellationTokenSource caller,
        Exception failure
    )
        : AggregateRebuilder<Ledger, Movement, LedgerStream, BalanceRow>(
            database,
            "ledger",
            new LedgerStateMapping(),
            new LedgerHistoryReader(database)
        )
    {
        protected override Ledger Rehydrate(LedgerStream header, IReadOnlyList<Movement> events)
        {
            caller.Cancel();
            throw failure;
        }
    }

    private sealed class FailingCommit(CancellationTokenSource caller) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw new CancelledStatement();
        }
    }
}
