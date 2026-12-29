using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class InboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<InboxWorker<TStore>> logger,
    string subscriptionKey,
    WorkerPollingOptions polling,
    TimeProvider timeProvider
) : SequentialWorker(scopes, polling, timeProvider)
{
    protected override void RequireServices(IServiceProvider services) => _ = Resolve(services);

    // Begins, runs the step once, commits once and disposes; an exception from the step
    // disposes the transaction, which rolls it back.
    protected override async Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var (processor, handler, transactions) = Resolve(services);
        await using var transaction = await DatabaseCancellation.AwaitAndTranslateAsync(
            BeginAsync(),
            cancellationToken
        );
        try
        {
            var result = await processor.ProcessAsync(
                transaction.Transaction,
                subscriptionKey,
                handler,
                batchSize: 1,
                cancellationToken
            );
            await transaction.CommitAsync();
            return result.Outcomes > 0;
        }
        catch (Exception failure) when (IsReportable(failure, cancellationToken))
        {
            // Before the transaction is disposed: a disposal that fails too would replace it.
            Report(failure);
            return null;
        }

        // The application's source can throw before it returns its task.
        async Task<IInboxTransaction> BeginAsync() =>
            await transactions.BeginAsync(cancellationToken);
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

    private (
        IInboxProcessor<TStore>,
        IInboxHandler<TStore>,
        IInboxTransactionSource<TStore>
    ) Resolve(IServiceProvider services) =>
        (
            services.GetRequiredService<IInboxProcessor<TStore>>(),
            services.GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey),
            services.GetRequiredService<IInboxTransactionSource<TStore>>()
        );
}
