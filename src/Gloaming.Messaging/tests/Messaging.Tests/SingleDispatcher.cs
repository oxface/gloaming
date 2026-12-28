using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// The base of a dispatcher without batch support: both batch steps throw.
internal abstract class SingleDispatcher<TStore>(
    IMessagePublisher publisher,
    OutboxDispatchOptions options,
    ILogger? logger = null
) : OutboxDispatcher<TStore>(publisher, options, null, logger, null)
{
    protected override Task<IReadOnlyList<RetainedOutgoing>> ClaimBatchAsync(
        DbTransaction transaction,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException();

    protected override Task<IReadOnlySet<Guid>> CompleteBatchAsync(
        DbTransaction transaction,
        IReadOnlyList<Guid> messageIds,
        Guid leaseToken
    ) => throw new NotSupportedException();
}
