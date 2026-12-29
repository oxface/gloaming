using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Tests;

// What the commit of a claim does with the caller's cancellation and with its own failure. The
// dispatcher is the shipped sequence, which every database runs, over storage steps without a
// database, so that a test can act between the claim and its commit and inside the commit.
public sealed class OutboxClaimCommitTests
{
    private static readonly Guid MessageId = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Claim_WhoseStatementFails_IsRolledBackAndNotPublished()
    {
        var failure = new IOException("connection lost");
        var storage = new Storage { Found = true, OnClaim = () => Task.FromException(failure) };

        Assert.Same(
            failure,
            await Assert.ThrowsAsync<IOException>(() => DispatchAsync(storage, Token))
        );

        Assert.Equal(["claim", "roll back"], storage.Steps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_CancelledBeforeItsCommit_IsRolledBackAndNotPublished(bool found)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage { Found = found, OnClaim = caller.CancelAsync };

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DispatchAsync(storage, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(["claim", "roll back"], storage.Steps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_CancelledDuringItsCommit_IsCommittedAndNotPublished(bool found)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var storage = new Storage { Found = found, OnCommit = caller.CancelAsync };

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DispatchAsync(storage, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(["claim", "commit"], storage.Steps);
    }

    // A cancellation that arrives during the commit doesn't hide that its outcome is unknown.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Claim_WhoseCommitFails_ThrowsNotConfirmedAndIsNotPublished(
        bool found,
        bool cancelled
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        // A driver can report a timeout of its own as a cancellation.
        Exception failure = cancelled
            ? new OperationCanceledException("the driver gave up")
            : new IOException("connection lost");
        var storage = new Storage
        {
            Found = found,
            OnCommit = async () =>
            {
                if (cancelled)
                    await caller.CancelAsync();
                throw failure;
            },
        };

        var unconfirmed = await Assert.ThrowsAsync<OutboxClaimNotConfirmedException>(() =>
            DispatchAsync(storage, caller.Token)
        );

        Assert.Same(failure, unconfirmed.InnerException);
        Assert.Equal(found ? [MessageId] : [], unconfirmed.MessageIds);
        Assert.Equal(["claim", "roll back"], storage.Steps);
    }

    [Fact]
    public void MessageIds_WhenTheCallersListChanges_StayAsGiven()
    {
        List<Guid> selected = [Guid.NewGuid(), Guid.NewGuid()];
        Guid[] given = [.. selected];
        var unconfirmed = new OutboxClaimNotConfirmedException(selected, new TimeoutException());

        selected.Reverse();
        selected.Add(Guid.NewGuid());

        Assert.Equal(given, unconfirmed.MessageIds);
    }

    [Fact]
    public void MessageIds_GivenNull_AreRefused() =>
        Assert.Throws<ArgumentNullException>("messageIds", () =>
            new OutboxClaimNotConfirmedException(null!, new TimeoutException())
        );

    private static Task<OutboxDispatchResult> DispatchAsync(
        Storage storage,
        CancellationToken caller
    ) => new Dispatcher(storage).DispatchAsync(new UnusedConnection(), 1, caller);

    private sealed class Store;

    // Records the steps, and runs a test's action after the claim's statement or inside its commit.
    private sealed class Storage : IMessagePublisher
    {
        public bool Found { get; init; }
        public Func<Task>? OnClaim { get; init; }
        public Func<Task>? OnCommit { get; init; }
        public List<string> Steps { get; } = [];

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Steps.Add("publish");
            return Task.CompletedTask;
        }
    }

    private sealed class Dispatcher(Storage storage)
        : OutboxDispatcher<Store>(storage, new(), null, null, null)
    {
        protected override ValueTask<DbTransaction> BeginTransactionAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new Transaction(storage));

        protected override async Task<IReadOnlyList<RetainedOutgoing>> ClaimAsync(
            DbTransaction transaction,
            Guid leaseToken,
            int batchSize,
            CancellationToken cancellationToken
        )
        {
            storage.Steps.Add("claim");
            if (storage.OnClaim is { } act)
                await act();

            return storage.Found
                ? [new(MessageId, "orders", "placed", 1, "{}", null, null, null, null, null, 0, 0)]
                : [];
        }

        protected override Task<IReadOnlySet<Guid>> CompleteAsync(
            DbTransaction transaction,
            IReadOnlyList<Guid> messageIds,
            Guid leaseToken
        ) => Task.FromResult<IReadOnlySet<Guid>>(messageIds.ToHashSet());

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken,
            AccountedFailure failure
        ) => Task.FromResult(true);
    }

    private sealed class Transaction(Storage storage) : DbTransaction
    {
        private bool _committed;

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new UnusedConnection();

        // A driver may act on a token that it gets, so the commit must get none.
        public override async Task CommitAsync(CancellationToken cancellationToken)
        {
            Assert.False(cancellationToken.CanBeCanceled);
            if (storage.OnCommit is { } act)
                await act();

            _committed = true;
            storage.Steps.Add("commit");
        }

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();

        public override ValueTask DisposeAsync()
        {
            if (!_committed)
                storage.Steps.Add("roll back");

            return base.DisposeAsync();
        }
    }
}
