using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class InboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<InboxWorker<TStore>> logger,
    string subscriptionKey,
    PollingDelays delays
) : SequentialWorker<InboxWorker<TStore>.Attempt>(scopes, delays)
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
        InboxProcessingResult? result = null;
        try
        {
            await using var transaction = await attempt.Transactions.BeginAsync(cancellationToken);
            result = await attempt.Processor.ProcessNextAsync(
                transaction.Transaction,
                subscriptionKey,
                attempt.Handler,
                cancellationToken
            );
            await transaction.CommitAsync();
        }
        catch (Exception failure) when (result == InboxProcessingResult.FailureRecorded)
        {
            // A rejected or lost commit, or a failed disposal after it, leaves the recorded
            // failure unconfirmed: another attempt would run the handler again without charging
            // the delivery.
            throw new CommitNotConfirmed(failure);
        }

        return result != InboxProcessingResult.NoWork;
    }

    // Unconfirmed accounting in the step, or a failed commit after it recorded a failure, stops
    // the worker.
    protected override Exception? Unconfirmed(Exception failure) =>
        failure switch
        {
            InboxFailureAccountingException => failure,
            CommitNotConfirmed commit => commit.InnerException,
            _ => null,
        };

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
        Message = "Inbox failure accounting was not confirmed for {SubscriptionKey}: the commit failed after the step recorded a failure; stopping the worker."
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
        IInboxHandler<TStore> Handler,
        IInboxTransactionSource<TStore> Transactions
    );

    // Carries a commit failure out of the attempt; the loop logs and rethrows the failure itself.
    private sealed class CommitNotConfirmed(Exception failure)
        : Exception(failure.Message, failure);
}
