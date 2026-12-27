using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.EntityFrameworkCore;

// Only a save of a model that declares the capability dispatches raised events, so the sink
// refuses them for any other model rather than buffer events nothing would handle.
internal sealed class ModuleSink<TContext, TModule>(IServiceProvider provider) : IEventSink<TModule>
    where TContext : DbContext
{
    private EventReactionDispatcher<TModule>? _dispatcher;

    public void Raise(object eventData)
    {
        if (_dispatcher is null)
        {
            if (
                !provider
                    .GetRequiredService<TContext>()
                    .Model.IsSaveCapabilityRequired(
                        EventReactionServiceCollectionExtensions.CapabilityKey
                    )
            )
                throw new InvalidOperationException(
                    $"Call ConfigureEventReactions in {typeof(TContext).Name}'s model; without it no save dispatches the events raised for {typeof(TModule).Name}."
                );

            _dispatcher = provider.GetRequiredService<EventReactionDispatcher<TModule>>();
        }

        _dispatcher.Sink.Raise(eventData);
    }
}
