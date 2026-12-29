using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Hosting;

internal sealed partial class OutboxWorker<TStore>(
    IServiceScopeFactory scopes,
    ILogger<OutboxWorker<TStore>> logger,
    WorkerPollingOptions polling,
    int batchSize,
    TimeProvider timeProvider
) : SequentialWorker(scopes, polling, timeProvider)
{
    // How many message IDs an entry about several messages names. Ten make a text under 400
    // characters, which a log backend keeps whole, and are enough to find rows with. The entry's
    // count says how many there are, and the exception holds all of them.
    private const int MaxLoggedMessageIds = 10;

    protected override void RequireServices(IServiceProvider services) => _ = Resolve(services);

    protected override async Task<bool?> AttemptAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var (dispatcher, connections) = Resolve(services);
        // Neither the worker nor the dispatcher closes the connection; the attempt's scope does,
        // for example by disposing the context that owns it.
        var connection = await DatabaseCancellation.AwaitAndTranslateAsync(
            OpenAsync(),
            cancellationToken
        );
        var result = await dispatcher.DispatchAsync(connection, batchSize, cancellationToken);
        // A batch of which no message was published, and at least one failed, suggests that the
        // transport takes nothing. Going straight on would then spend the failure budgets of the
        // backlog a whole batch at a time. The dispatcher has logged each of those failures.
        if (batchSize > 1 && result is { Published: 0, FailuresRecorded: > 0 })
            return null;

        return result.Claimed > 0;

        // The application's source can throw before it returns its task.
        async Task<DbConnection> OpenAsync() => await connections.OpenAsync(cancellationToken);
    }

    protected override void LogFailure(Exception failure)
    {
        switch (failure)
        {
            case OutboxOutcomeNotConfirmedException unconfirmed:
                if (unconfirmed.CompletionFailures.Count > 0)
                    Report(() => LogCompletions(unconfirmed.CompletionFailures));

                if (unconfirmed.AccountingFailures.Count > 0)
                    Report(() => LogAccountings(unconfirmed.AccountingFailures));

                break;
            case OutboxClaimNotConfirmedException { MessageIds.Count: > 1 } claim:
                ClaimOfSeveralNotConfirmed(
                    logger,
                    claim,
                    claim.MessageIds.Count,
                    FirstIds(claim.MessageIds)
                );
                break;
            case OutboxClaimNotConfirmedException claim:
                ClaimNotConfirmed(logger, claim, claim.MessageIds is [var only] ? only : null);
                break;
            default:
                DispatchFailed(logger, failure);
                break;
        }
    }

    protected override void LogLoggerFault(Exception fault) => DispatchFailed(logger, fault);

    // One entry for the completions and one for the failure records, however many messages they
    // hold, each reported on its own. Each carries the first failure of its group and not the
    // exception of the dispatch, whose text has a line for every message.
    private void LogCompletions(IReadOnlyList<OutboxCompletionException> completions)
    {
        if (completions is [var only])
            CompletionNotConfirmed(logger, only, only.MessageId);
        else
            CompletionsNotConfirmed(
                logger,
                completions[0],
                completions.Count,
                FirstIds(completions.Select(failure => failure.MessageId))
            );
    }

    // The error of an unreadable envelope can quote a stored value, so its entry leaves it out.
    private void LogAccountings(IReadOnlyList<OutboxFailureAccountingException> accountings)
    {
        var first = accountings[0];
        if (accountings.Count > 1)
            AccountingsNotConfirmed(
                logger,
                first.RetainedEnvelopeUnreadable ? first.AccountingFailure : first,
                accountings.Count,
                FirstIds(accountings.Select(failure => failure.MessageId))
            );
        else if (first.RetainedEnvelopeUnreadable)
            UnreadableAccountingNotConfirmed(
                logger,
                first.AccountingFailure,
                first.MessageId,
                first.PublicationFailure.GetType().FullName
            );
        else
            AccountingNotConfirmed(logger, first, first.MessageId);
    }

    // One text, because a structured log can write a list as the name of its type.
    private static string FirstIds(IEnumerable<Guid> messageIds) =>
        string.Join(", ", messageIds.Take(MaxLoggedMessageIds));

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox failure accounting was not confirmed for {MessageId}; retrying in a fresh scope."
    )]
    private static partial void AccountingNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid messageId
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox failure accounting was not confirmed for {MessageId}, whose stored envelope is unreadable ({FailureType}); retrying in a fresh scope."
    )]
    private static partial void UnreadableAccountingNotConfirmed(
        ILogger logger,
        Exception accountingFailure,
        Guid messageId,
        string? failureType
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox completion was not confirmed for {MessageId}; retrying in a fresh scope."
    )]
    private static partial void CompletionNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid messageId
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox failure accounting was not confirmed for {MessageCount} messages, first {MessageIds}; retrying in a fresh scope."
    )]
    private static partial void AccountingsNotConfirmed(
        ILogger logger,
        Exception firstFailure,
        int messageCount,
        string messageIds
    );

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Outbox completion was not confirmed for {MessageCount} messages, first {MessageIds}; retrying in a fresh scope."
    )]
    private static partial void CompletionsNotConfirmed(
        ILogger logger,
        Exception firstFailure,
        int messageCount,
        string messageIds
    );

    // Not critical: nothing was published, and the claim expires by itself.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox claim was not confirmed for {MessageId}; nothing was published. Retrying in a fresh scope."
    )]
    private static partial void ClaimNotConfirmed(
        ILogger logger,
        Exception exception,
        Guid? messageId
    );

    // A claim of several messages is one entry too. MessageId holds a single ID, or null.
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox claim was not confirmed for {MessageCount} messages, first {MessageIds}; nothing was published. Retrying in a fresh scope."
    )]
    private static partial void ClaimOfSeveralNotConfirmed(
        ILogger logger,
        Exception exception,
        int messageCount,
        string messageIds
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Outbox dispatch failed; its outcome may already be recorded. Retrying in a fresh scope."
    )]
    private static partial void DispatchFailed(ILogger logger, Exception exception);

    private static (IOutboxDispatcher<TStore>, IOutboxConnectionSource<TStore>) Resolve(
        IServiceProvider services
    ) =>
        (
            services.GetRequiredService<IOutboxDispatcher<TStore>>(),
            services.GetRequiredService<IOutboxConnectionSource<TStore>>()
        );
}
