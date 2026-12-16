using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class InboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<InboxWorker<TStore>> logger,
    string subscriptionKey,
    PollingDelays delays,
    Func<
        IServiceProvider,
        Func<DbTransaction, Task<InboxProcessingResult>>,
        CancellationToken,
        Task<InboxProcessingResult>
    > inTransaction
) : SequentialWorker<IInboxProcessor<TStore>>(scopes, delays)
{
    // Startup also validates the subscription's handler binding. Every processing attempt
    // resolves its own handler in its own scope.
    protected override void ValidateBindings(IServiceProvider services)
    {
        base.ValidateBindings(services);
        _ = services.GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey);
    }

    protected override async Task<bool> AttemptAsync(
        IServiceProvider services,
        IInboxProcessor<TStore> operation,
        CancellationToken cancellationToken
    )
    {
        var handler = services.GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey);
        var result = await inTransaction(
            services,
            transaction =>
                operation.ProcessNextAsync(
                    transaction,
                    subscriptionKey,
                    handler,
                    cancellationToken
                ),
            cancellationToken
        );
        return result != InboxProcessingResult.NoWork;
    }

    protected override bool IsUnconfirmed(Exception failure) =>
        failure is InboxFailureAccountingException;

    protected override void LogUnconfirmed(Exception failure)
    {
        if (failure is InboxFailureAccountingException accounting)
            AccountingNotConfirmed(
                logger,
                accounting,
                accounting.SubscriptionKey,
                accounting.ProducerKey,
                accounting.MessageId
            );
    }

    protected override void LogFailure(Exception failure) =>
        ProcessingFailed(logger, failure, subscriptionKey);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Inbox failure accounting was not confirmed for {SubscriptionKey}/{ProducerKey}/{MessageId}; stopping the worker."
    )]
    private static partial void AccountingNotConfirmed(
        ILogger logger,
        Exception exception,
        string subscriptionKey,
        string producerKey,
        Guid messageId
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Inbox processing failed for {SubscriptionKey}; retrying in a fresh scope."
    )]
    private static partial void ProcessingFailed(
        ILogger logger,
        Exception exception,
        string subscriptionKey
    );
}
