using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.EntityFrameworkCore.Hosting;

internal sealed partial class InboxWorker<TDbContext>(
    IServiceScopeFactory scopes,
    ILogger<InboxWorker<TDbContext>> logger,
    string subscriptionKey,
    PollingDelays delays
) : SequentialWorker<IInboxProcessor<TDbContext>>(scopes, delays)
    where TDbContext : DbContext
{
    // Startup also validates the subscription's handler binding. Every processing attempt
    // resolves its own handler in its own scope.
    protected override void ValidateBindings(IServiceProvider services)
    {
        base.ValidateBindings(services);
        _ = services.GetRequiredKeyedService<IInboxHandler<TDbContext>>(subscriptionKey);
    }

    protected override async Task<bool> AttemptAsync(
        IInboxProcessor<TDbContext> operation,
        CancellationToken cancellationToken
    ) =>
        await operation.ProcessNextAsync(subscriptionKey, cancellationToken)
        != InboxProcessingResult.NoWork;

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
