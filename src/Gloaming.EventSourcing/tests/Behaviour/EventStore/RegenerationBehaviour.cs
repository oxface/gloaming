using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Independent direct-JSON adopter: no Wholesale, tenancy, codec, actor or host policy.
// RegenerationContentionBehaviour has the attempts that meet another writer.
public abstract class RegenerationBehaviour(TestDatabase provider) : RegenerationProof(provider)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrCorruptState_WithoutACallerTransaction_IsRegeneratedAndCommitted(
        bool missing
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(
            Provider,
            connection,
            missing ? DeleteStateSql(Provider) : SetStateSql(Provider, "[]")
        );
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();
        var result = await Executor(container).RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, result.CapturedHead!.Version);
        Assert.Null(result.CleanupFailure);
        Assert.Single(native.Contexts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(Provider, connection, id);
        var repeated = await Executor(container)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, repeated.Status);
        await AssertCommittedAsync(Provider, connection, id);
    }

    [Fact]
    public async Task UnknownStreamId_OnRegeneration_IsNotFoundWithoutSaveCommitOrRetry()
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateSql(Provider, """{"Amount":99}"""));
        var native = new SaveObservation(Isolation);
        var transactions = new TransactionObservation();
        await using var container = Services(connection, native, transactions)
            .BuildServiceProvider();
        var result = await Executor(container)
            .RegenerateAsync(Guid.NewGuid(), new() { MaxAttempts = 3 }, cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.NotFound, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.Null(result.CapturedHead);
        Assert.Null(result.CleanupFailure);
        Assert.Empty(native.Contexts);
        Assert.Equal(0, transactions.Commits);
        await AssertCommittedAsync(Provider, connection, id, 99);
    }

    [Fact]
    public async Task CommitAcknowledgment_WhenLost_IsThrownAsUnconfirmedWithoutRetry()
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateSql(Provider, """{"Amount":99}"""));
        var loss = new IOException("Injected acknowledgment loss after the real commit.");
        var transactions = new TransactionObservation { AcknowledgmentLoss = loss };
        await using var container = Services(connection, transactions).BuildServiceProvider();
        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            Executor(container)
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Same(loss, uncertain.InnerException);
        Assert.Equal(
            (id, null, null),
            (uncertain.StreamId, uncertain.ProjectionName, uncertain.Generation)
        );
        Assert.Equal(1, transactions.Commits);
        // PostgreSQL really committed; only the acknowledgment was lost.
        await AssertCommittedAsync(Provider, connection, id);

        transactions.AcknowledgmentLoss = null;
        var replayed = await Executor(container)
            .RegenerateAsync(id, new(), cancellationToken: Token);
        Assert.Equal(AggregateRegenerationStatus.Completed, replayed.Status);
        await AssertCommittedAsync(Provider, connection, id);
    }

    // A cleanup failure is kept beside an acknowledged commit, never replaces the operation's own
    // failure, and is thrown when the attempt committed nothing.
    [Theory]
    [InlineData("commit")]
    [InlineData("cancel")]
    [InlineData("not-found")]
    public async Task CleanupFailure_AfterCommitCancellationOrNotFound_IsThrownOnlyForNotFound(
        string outcome
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateSql(Provider, """{"Amount":99}"""));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation)
        {
            AfterSave = outcome == "cancel" ? cancellation.CancelAsync : null,
        };
        var services = Services(connection, native);
        services.AddScoped<CleanupFailure>();
        await using var container = services.BuildServiceProvider();
        int attempts = 0;
        var operation = Executor(container, scope =>
            {
                attempts++;
                _ = scope.GetRequiredService<CleanupFailure>();
            })
            .RegenerateAsync(
                outcome == "not-found" ? Guid.NewGuid() : id,
                new() { MaxAttempts = 3 },
                cancellationToken: cancellation.Token
            );
        if (outcome == "commit")
        {
            var result = await operation;
            Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
            Assert.Equal(2, result.CapturedHead!.Version);
            Assert.IsType<IOException>(result.CleanupFailure);
        }
        else if (outcome == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        else
            await Assert.ThrowsAsync<IOException>(() => operation);

        Assert.Equal(1, attempts);
        AssertDisposed(native.Contexts);
        await AssertCommittedAsync(Provider, connection, id, outcome == "commit" ? 15 : 99);
    }

    // The rebuild ends without observing the token. Cancellation is still thrown, after a cleanup
    // whose own failure stays secondary.
    [Fact]
    public async Task Cancellation_BeforeANotFoundOutcome_IsThrownInsteadOfIt()
    {
        var (connection, id) = await SeedAsync(Provider);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var native = new SaveObservation(Isolation);
        var transactions = new TransactionObservation();
        var services = Services(connection, native, transactions);
        services.AddScoped<CleanupFailure>();
        services.AddScoped<IAggregateRebuilder<Ledger>>(_ => new DelegateRebuilder(
            async (_, _) =>
            {
                await cancellation.CancelAsync();
                return null;
            }
        ));
        await using var container = services.BuildServiceProvider();
        LedgerDatabase? captured = null;
        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Executor(container, scope =>
                {
                    _ = scope.GetRequiredService<CleanupFailure>();
                    captured = scope.GetRequiredService<LedgerDatabase>();
                })
                .RegenerateAsync(id, new(), cancellationToken: cancellation.Token)
        );
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.Empty(native.Contexts);
        Assert.Equal(0, transactions.Commits);
        AssertDisposed([captured!]);
        await AssertCommittedAsync(Provider, connection, id);
    }

    [Fact]
    public async Task InlineStateAheadOfItsHeader_OnRegeneration_IsRejectedAsCorruptWithoutRetry()
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateVersionSql(Provider, 4));
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();
        int attempts = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Executor(container, _ => attempts++)
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Equal(1, attempts);
        Assert.Empty(native.Contexts);
    }
}
