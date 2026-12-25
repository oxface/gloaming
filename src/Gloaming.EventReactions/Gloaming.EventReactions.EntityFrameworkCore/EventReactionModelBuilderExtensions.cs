using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.EntityFrameworkCore;

/// <summary>Model selection for local reactions run by the save coordinator.</summary>
public static class EventReactionModelBuilderExtensions
{
    /// <summary>Marks this native model as requiring the event-reactions capability, which AddEventReactions registers with the save coordinator.</summary>
    public static ModelBuilder ConfigureEventReactions(this ModelBuilder model) =>
        model.HasSaveCapability(
            EventReactionServiceCollectionExtensions.CapabilityKey,
            nameof(EventReactionServiceCollectionExtensions.AddEventReactions)
        );
}
