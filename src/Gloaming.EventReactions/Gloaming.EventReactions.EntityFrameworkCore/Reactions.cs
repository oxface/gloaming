using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.EntityFrameworkCore;

// Dispatches the events the save's sources raise, in the operation's scope.
internal sealed class Reactions<TContext, TModule>(
    IServiceProvider provider,
    EventReactionRegistration<TContext, TModule> registration
) : ISaveCapability<TContext>
    where TContext : DbContext
{
    public string Key => EventReactionServiceCollectionExtensions.CapabilityKey;

    public SaveCapabilityPhase Phase => SaveCapabilityPhase.Prepare;

    public void Run(TContext context)
    {
        var sources = Admit(context);
        provider.GetRequiredService<EventReactionDispatcher<TModule>>().Dispatch(sources);
    }

    public Task RunAsync(TContext context, CancellationToken cancellationToken)
    {
        var sources = Admit(context);
        return provider
            .GetRequiredService<EventReactionDispatcher<TModule>>()
            .DispatchAsync(sources, cancellationToken);
    }

    // The reactions take TContext from this provider, so what they add for a save on another
    // instance is lost. The root provider doesn't see the events a request scope raised, so
    // there the save is refused with nothing pending too. This runs before the dispatch: a
    // failure inside it would mark the dispatcher failed, and the root's serves later saves.
    private SaveSources<TContext, TModule> Admit(TContext context)
    {
        var sources = new SaveSources<TContext, TModule>(context, provider, registration);
        if (
            provider.GetService<TContext>() is { } received
            && !ReferenceEquals(received, context)
            && (
                ReferenceEquals(
                    provider,
                    provider.GetRequiredService<RootServiceProvider>().Provider
                ) || sources.HasPending()
            )
        )
            throw new InvalidOperationException(
                $"Event reactions of {typeof(TContext).Name} would receive another instance of it than the one saving: register it with AddDbContext, context and options both scoped (a singleton factory registered before AddDbContext leaves singleton options), and save the instance that the operation's scope provides."
            );

        return sources;
    }
}
