using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class InboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<InboxWorker<TStore>> logger,
    string subscriptionKey,
    PollingDelays delays,
    TimeProvider timeProvider
) : SequentialWorker<InboxWorker<TStore>.Attempt>(scopes, delays, timeProvider)
{
    // Startup validates the processor, the subscription's handler and the transaction source;
    // every attempt resolves them in its own scope, outside the retry catch.
    protected override Attempt Resolve(IServiceProvider services) =>
        new(
            services.GetRequiredService<IInboxProcessor<TStore>>(),
            services.GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey),
            services.GetRequiredService<IInboxTransactionSource<TStore>>()
        );

    // Begins, runs the step once, commits once and disposes; an exception from the step
    // disposes the transaction, which rolls it back.
    protected override async Task<bool> AttemptAsync(
        Attempt attempt,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await attempt.Transactions.BeginAsync(cancellationToken);
        var result = await attempt.Processor.ProcessNextAsync(
            transaction.Transaction,
            subscriptionKey,
            attempt.Handler,
            cancellationToken
        );
        await transaction.CommitAsync();
        return result != InboxProcessingResult.NoWork;
    }

    protected override void LogFailure(Exception failure)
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
            ProcessingFailed(logger, failure, subscriptionKey);
    }

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Inbox failure accounting was not confirmed for {SubscriptionKey}/{ProducerKey}/{MessageId}; retrying in a fresh scope."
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

    // What one attempt calls, resolved in its scope.
    internal readonly record struct Attempt(
        IInboxProcessor<TStore> Processor,
        IInboxHandler<TStore> Handler,
        IInboxTransactionSource<TStore> Transactions
    );
}
