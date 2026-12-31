using System.Data.Common;
using Gloaming.Messaging.TestSupport;

namespace Gloaming.Messaging.Tests;

public sealed class DeadLetterContractTests
{
    [Fact]
    public void OutboxDeadLetter_PublicProperties_OmitPayloadTenantTraceCorrelationAndLeaseToken()
    {
        var names = typeof(OutboxDeadLetter).GetProperties().Select(property => property.Name);
        Assert.Empty(
            names.Intersect([
                "Payload",
                "TenantKey",
                "TraceParent",
                "TraceState",
                "CorrelationId",
                "CausationId",
                "LeaseToken",
                "Exception",
            ])
        );
    }

    // An application's own implementation, such as a test double, compiles without the member.
    [Fact]
    public async Task Discard_OnAnImplementationWithoutIt_ThrowsNotSupported()
    {
        var token = TestContext.Current.CancellationToken;
        var transaction = new UntouchableTransaction();
        var id = Guid.NewGuid();
        IOutboxDeadLetters<Store> outbox = new OwnOutboxDeadLetters();
        IInboxDeadLetters<Store> inbox = new OwnInboxDeadLetters();

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            outbox.DiscardAsync(transaction, "exports", id, 1, token)
        );
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            inbox.DiscardAsync(transaction, "render", "exports", id, id, 1, token)
        );
    }

    private sealed class Store;

    private sealed class OwnOutboxDeadLetters : IOutboxDeadLetters<Store>
    {
        public Task<DeadLetterPage<OutboxDeadLetter>> ListAsync(
            DbTransaction transaction,
            string routeKey,
            DeadLetterQuery query,
            CancellationToken cancellationToken = default
        ) => throw new NotImplementedException();

        public Task<OutboxDeadLetter?> GetAsync(
            DbTransaction transaction,
            string routeKey,
            Guid messageId,
            CancellationToken cancellationToken = default
        ) => throw new NotImplementedException();

        public Task<DeadLetterRedriveResult> RedriveAsync(
            DbTransaction transaction,
            string routeKey,
            Guid messageId,
            long expectedRevision,
            CancellationToken cancellationToken = default
        ) => throw new NotImplementedException();
    }

    private sealed class OwnInboxDeadLetters : IInboxDeadLetters<Store>
    {
        public Task<DeadLetterPage<InboxDeadLetter>> ListAsync(
            DbTransaction transaction,
            string subscriptionKey,
            string producerKey,
            DeadLetterQuery query,
            CancellationToken cancellationToken = default
        ) => throw new NotImplementedException();

        public Task<InboxDeadLetter?> GetAsync(
            DbTransaction transaction,
            string subscriptionKey,
            string producerKey,
            Guid messageId,
            CancellationToken cancellationToken = default
        ) => throw new NotImplementedException();

        public Task<DeadLetterRedriveResult> RedriveAsync(
            DbTransaction transaction,
            string subscriptionKey,
            string producerKey,
            Guid messageId,
            Guid expectedReceiptId,
            long expectedRevision,
            CancellationToken cancellationToken = default
        ) => throw new NotImplementedException();
    }
}
