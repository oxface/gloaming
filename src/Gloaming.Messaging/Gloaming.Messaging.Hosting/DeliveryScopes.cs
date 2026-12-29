using System.Data.Common;
using System.Runtime.ExceptionServices;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Hosting;

// Runs one processing step whose deliveries each have a scope of their own, with a handler, a tenant
// and an actor that no other delivery has seen.
// A scope that can't be set up is no failure of its delivery, but the step records whatever its
// handler throws. Only a handler that ends because the step was cancelled leaves nothing recorded
// and ends the step at once. So a failed set-up cancels the step, and then takes the place of the
// cancellation.
internal sealed class DeliveryScopes<TStore> : IInboxHandler<TStore>, IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly string _subscriptionKey;
    private readonly Action<Exception> _reportDisposal;
    private readonly CancellationTokenSource _step;
    private ExceptionDispatchInfo? _setUpFailure;
    private IncomingMessage? _refused;

    // The report gets what a scope's disposal throws. That changes no outcome: the handler has ended.
    internal DeliveryScopes(
        IServiceScopeFactory scopes,
        string subscriptionKey,
        Action<Exception> reportDisposal,
        CancellationToken stoppingToken
    )
    {
        _scopes = scopes;
        _subscriptionKey = subscriptionKey;
        _reportDisposal = reportDisposal;
        _step = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
    }

    // The delivery whose scope could not be set up, once ProcessAsync has thrown the reason.
    internal IncomingMessage? NotSetUp { get; private set; }

    internal async Task<InboxProcessingResult> ProcessAsync(
        IInboxProcessor<TStore> processor,
        DbTransaction transaction,
        int batchSize
    )
    {
        try
        {
            return await processor.ProcessAsync(
                transaction,
                _subscriptionKey,
                this,
                batchSize,
                _step.Token
            );
        }
        catch (OperationCanceledException) when (_setUpFailure is not null)
        {
            NotSetUp = _refused;
            _setUpFailure.Throw();
            throw;
        }
    }

    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        AsyncServiceScope? scope = null;
        try
        {
            IInboxHandler<TStore> handler;
            try
            {
                var opened = _scopes.CreateAsyncScope();
                scope = opened;
                handler = await SetUpAsync(opened.ServiceProvider, delivery, cancellationToken);
            }
            catch (Exception failure)
                when (failure is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            {
                _setUpFailure = ExceptionDispatchInfo.Capture(failure);
                _refused = delivery.Message;
                await CancelStepAsync();
                throw new OperationCanceledException(cancellationToken);
            }

            await handler.HandleAsync(delivery, cancellationToken);
        }
        finally
        {
            if (scope is { } opened)
                await DisposeAsync(opened);
        }
    }

    public void Dispose() => _step.Dispose();

    // The handler comes last, so that its constructor finds the scope's services in the transaction.
    private async Task<IInboxHandler<TStore>> SetUpAsync(
        IServiceProvider services,
        InboxDelivery delivery,
        CancellationToken cancellationToken
    )
    {
        if (services.GetService<IInboxTransactionJoin<TStore>>() is { } join)
            await DatabaseCancellation.AwaitAndTranslateAsync(JoinAsync(), cancellationToken);

        return services.GetRequiredKeyedService<IInboxHandler<TStore>>(_subscriptionKey);

        // The application's join can throw before it returns its task.
        async Task JoinAsync() => await join.JoinAsync(delivery, cancellationToken);
    }

    private async Task CancelStepAsync()
    {
        try
        {
            await _step.CancelAsync();
        }
        catch (AggregateException)
        {
            // A callback that an earlier handler left on its token. The step is cancelled all the same.
        }
    }

    private async Task DisposeAsync(AsyncServiceScope scope)
    {
        try
        {
            await scope.DisposeAsync();
        }
        catch (Exception failure)
        {
            _reportDisposal(failure);
        }
    }
}
