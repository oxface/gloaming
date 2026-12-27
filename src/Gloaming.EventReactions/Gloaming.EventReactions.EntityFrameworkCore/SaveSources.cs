using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.EntityFrameworkCore;

// A save's buffers on each wave, from the sources that the registration names. Running the
// reactions to a pending event requires the owning transaction.
internal sealed class SaveSources<TContext, TModule>(
    TContext context,
    IServiceProvider provider,
    EventReactionRegistration<TContext, TModule> registration
) : IPendingEventSource
    where TContext : DbContext
{
    public IEnumerable<PendingEvents> Collect()
    {
        var sources = registration.Collect(provider, context).ToArray();
        if (HasPending(sources) && CallerTransaction.FindOpen(context) is null)
            throw new InvalidOperationException(
                "Begin the owning transaction before running event reactions."
            );

        return sources;
    }

    internal bool HasPending() => HasPending(registration.Collect(provider, context).ToArray());

    private bool HasPending(PendingEvents[] sources) =>
        provider.GetRequiredService<EventReactionDispatcher<TModule>>().PendingCount > 0
        || sources.Any(source => source.Count > 0);
}
