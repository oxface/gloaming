using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.EventReactions.ReactionFacts;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.TestSupport;

public sealed record OrderState(Guid Id, decimal Amount, bool Submitted, long Version);

public sealed record AllowanceState(decimal Reserved, long Version, int Receipts, int Allocations);

// A test harness over one independently composed native EF consumer.
internal sealed class Scenario : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    internal Scenario(
        TestDatabase provider,
        string connection,
        int ceiling = 128,
        bool asyncOnly = false,
        params IInterceptor[] interceptors
    )
    {
        var services = new ServiceCollection();
        services.AddDirectOrdersModule(
            options => provider.Use(options, connection),
            events =>
            {
                events.MaxReactionInvocations = ceiling;
                if (asyncOnly)
                    events.AddReaction<OrderSubmitted, AsyncOnlyObserver<OrderSubmitted>>();
            }
        );
        services.ConfigureDbContext<DirectOrdersContext>(
            (_, options) => options.AddInterceptors(interceptors)
        );
        _provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        _scope = _provider.CreateAsyncScope();
        Context = _scope.ServiceProvider.GetRequiredService<DirectOrdersContext>();
    }

    internal DirectOrdersContext Context { get; }

    internal int PendingCount =>
        Context.Orders.Local.Sum(order => order.Events.Count)
        + Context.Allowances.Local.Sum(allowance => allowance.Events.Count)
        + _scope
            .ServiceProvider.GetRequiredService<EventReactionDispatcher<DirectOrdersModule>>()
            .PendingCount;

    internal void Seed(Guid id, decimal amount, decimal allowance = 100)
    {
        Context.Allowances.Add(DirectAllowance.Open(Context.Owner, allowance));
        AddDraft(id, amount);
    }

    internal void AddDraft(Guid id, decimal amount) =>
        Context.Orders.Add(DirectOrder.Draft(Context.Owner, id, amount));

    internal async Task SubmitAsync(Guid id, CancellationToken token) =>
        (await Context.Orders.SingleAsync(row => row.Id == id, token)).Submit();

    internal async Task<DirectOrder> DeleteAsync(Guid id, CancellationToken token)
    {
        var root = await Context.Orders.SingleAsync(row => row.Id == id, token);
        root.Delete();
        Context.Orders.Remove(root);
        return root;
    }

    internal void AcceptAllChanges() => Context.ChangeTracker.AcceptAllChanges();

    internal Task<OrderState?> ReadAsync(Guid id, CancellationToken token) =>
        Context
            .Orders.AsNoTracking()
            .Where(row => row.Id == id)
            .Select(row => new OrderState(row.Id, row.Amount, row.Submitted, row.Version))
            .SingleOrDefaultAsync(token);

    internal async Task<AllowanceState> StateAsync(CancellationToken token)
    {
        var allowance = await Context.Allowances.AsNoTracking().SingleAsync(token);
        return new(
            allowance.Reserved,
            allowance.Version,
            await Context.Receipts.CountAsync(token),
            await Context.Allocations.CountAsync(token)
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private sealed class AsyncOnlyObserver<TEvent> : IEventReaction<TEvent>
        where TEvent : notnull
    {
        public Task HandleAsync(TEvent fact, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
