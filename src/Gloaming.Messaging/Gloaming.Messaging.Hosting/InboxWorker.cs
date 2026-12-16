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
) : SequentialWorker<InboxWorker<TStore>.Attempt>(scopes, delays)
{
    // Set when the current attempt's step recorded a failure. A delegate failure after that (a
    // rejected or lost commit) leaves the accounting unconfirmed. The loop is sequential.
    private bool failureRecorded;

    // Startup validates the processor and the subscription's handler; every attempt resolves
    // both in its own scope, outside the retry catch.
    protected override Attempt Resolve(IServiceProvider services) =>
        new(
            services.GetRequiredService<IInboxProcessor<TStore>>(),
            services.GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey)
        );

    protected override async Task<bool> AttemptAsync(
        IServiceProvider services,
        Attempt attempt,
        CancellationToken cancellationToken
    )
    {
        failureRecorded = false;
        var result = await inTransaction(
            services,
            async transaction =>
            {
                var stepResult = await attempt.Processor.ProcessNextAsync(
                    transaction,
                    subscriptionKey,
                    attempt.Handler,
                    cancellationToken
                );
                failureRecorded = stepResult == InboxProcessingResult.FailureRecorded;
                return stepResult;
            },
            cancellationToken
        );
        return result != InboxProcessingResult.NoWork;
    }

    // A recorded failure that the delegate did not commit would run the handler again without
    // charging the delivery, so it stops the worker like unconfirmed accounting in the step.
    protected override bool IsUnconfirmed(Exception failure) =>
        failure is InboxFailureAccountingException || failureRecorded;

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
        else
            AccountingCommitUnconfirmed(logger, failure, subscriptionKey);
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
        Level = LogLevel.Critical,
        Message = "Inbox failure accounting was not confirmed for {SubscriptionKey}: the transaction delegate failed after the step recorded a failure; stopping the worker."
    )]
    private static partial void AccountingCommitUnconfirmed(
        ILogger logger,
        Exception exception,
        string subscriptionKey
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

    // What one attempt calls, resolved in its scope.
    internal readonly record struct Attempt(
        IInboxProcessor<TStore> Processor,
        IInboxHandler<TStore> Handler
    );
}
