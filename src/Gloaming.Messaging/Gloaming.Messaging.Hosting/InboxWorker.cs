using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class InboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<InboxWorker<TStore>> logger,
    string subscriptionKey,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : SequentialWorker(scopes, polling, timeProvider)
{
    private readonly IServiceScopeFactory _scopes = scopes;

    // How many more steps with an outcome take one delivery at a time.
    private int _singleSteps;

    protected override void RequireServices(IServiceProvider services)
    {
        _ = ResolveProcessor(services);
        _ = ResolveHandler(services);
        ResolveSource(services).VerifyInboxStep();
        if (batchSize > 1)
            _ = services.GetService<IInboxTransactionJoin<TStore>>();
    }

    // Begins, runs the step once, commits once and disposes; an exception from the step
    // disposes the transaction, which rolls it back.
    protected override async Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var processor = ResolveProcessor(services);
        // With a larger size each delivery's own scope resolves the handler, also while the worker
        // takes one at a time.
        var handler = batchSize == 1 ? ResolveHandler(services) : null;
        var transactions = ResolveSource(services);
        await using var transaction = await DatabaseCancellation.AwaitAndTranslateAsync(
            BeginAsync(),
            cancellationToken
        );
        bool disposalFailed = false;
        IncomingMessage? notSetUp = null;
        try
        {
            var result = handler is null
                ? await ProcessInScopesAsync()
                : await processor.ProcessAsync(
                    transaction.Transaction,
                    subscriptionKey,
                    handler,
                    batchSize,
                    cancellationToken
                );
            await transaction.CommitAsync();
            if (result.Outcomes > 0 && _singleSteps > 0)
                _singleSteps--;

            // A step that processed nothing and recorded a failure suggests that no handler can
            // succeed now. Going straight on would then spend the failure budgets of the backlog a
            // batch at a time. The processor has logged each of those failures.
            if (batchSize > 1 && result is { Processed: 0, FailuresRecorded: > 0 })
                return null;

            return disposalFailed ? null : result.Outcomes > 0;
        }
        catch (Exception failure) when (IsReportable(failure, cancellationToken))
        {
            // One delivery can end the transaction each time and take the outcomes before it along.
            // Alone, it takes no other with it.
            _singleSteps = batchSize;
            // Before the transaction is disposed: a disposal that fails too would replace it.
            if (notSetUp is null)
                Report(failure);
            else
                Report(() =>
                    DeliveryNotSetUp(
                        logger,
                        failure,
                        subscriptionKey,
                        notSetUp.ProducerKey,
                        notSetUp.MessageId
                    )
                );

            return null;
        }

        // The application's source can throw before it returns its task.
        async Task<IInboxTransaction> BeginAsync() =>
            await transactions.BeginAsync(cancellationToken);

        async Task<InboxProcessingResult> ProcessInScopesAsync()
        {
            using var deliveries = new DeliveryScopes<TStore>(
                _scopes,
                subscriptionKey,
                ReportDisposal,
                cancellationToken
            );
            try
            {
                return await deliveries.ProcessAsync(
                    processor,
                    transaction.Transaction,
                    _singleSteps > 0 ? 1 : batchSize
                );
            }
            finally
            {
                notSetUp = deliveries.NotSetUp;
            }
        }

        void ReportDisposal(Exception failure)
        {
            if (!IsReportable(failure, cancellationToken))
                return;

            disposalFailed = true;
            Report(failure);
        }
    }

    protected override void LogFailure(Exception failure)
    {
        switch (failure)
        {
            case InboxFailureAccountingException { RetainedEnvelopeUnreadable: true } accounting:
                UnreadableAccountingNotConfirmed(
                    logger,
                    accounting.AccountingFailure,
                    accounting.SubscriptionKey,
                    accounting.ProducerKey,
                    accounting.MessageId,
                    accounting.ProcessingFailure.GetType().FullName
                );
                break;
            case InboxFailureAccountingException accounting:
                AccountingNotConfirmed(
                    logger,
                    accounting,
                    accounting.SubscriptionKey,
                    accounting.ProducerKey,
                    accounting.MessageId
                );
                break;
            default:
                ProcessingFailed(logger, failure, subscriptionKey);
                break;
        }
    }

    protected override void LogLoggerFault(Exception fault) =>
        ProcessingFailed(logger, fault, subscriptionKey);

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
        Level = LogLevel.Critical,
        Message = "Inbox failure accounting was not confirmed for {SubscriptionKey}/{ProducerKey}/{MessageId}, whose stored envelope is unreadable ({FailureType}); retrying in a fresh scope."
    )]
    private static partial void UnreadableAccountingNotConfirmed(
        ILogger logger,
        Exception accountingFailure,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        string? failureType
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

    // Nothing was recorded, so the delivery stays first in the queue. The entry says which one it is.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Inbox delivery {SubscriptionKey}/{ProducerKey}/{MessageId} got no scope of its own and nothing was recorded for it; retrying in a fresh scope."
    )]
    private static partial void DeliveryNotSetUp(
        ILogger logger,
        Exception exception,
        string subscriptionKey,
        string producerKey,
        Guid messageId
    );

    private static IInboxProcessor<TStore> ResolveProcessor(IServiceProvider services) =>
        services.GetRequiredService<IInboxProcessor<TStore>>();

    private static IInboxTransactionSource<TStore> ResolveSource(IServiceProvider services) =>
        services.GetRequiredService<IInboxTransactionSource<TStore>>();

    private IInboxHandler<TStore> ResolveHandler(IServiceProvider services) =>
        services.GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey);
}
