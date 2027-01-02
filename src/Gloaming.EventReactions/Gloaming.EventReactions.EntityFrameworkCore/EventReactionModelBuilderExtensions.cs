using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.EntityFrameworkCore;

/// <summary>Declares in an EF model that its saves run event reactions.</summary>
public static class EventReactionModelBuilderExtensions
{
    /// <summary>Declares that the save coordinator must run event reactions for contexts of this
    /// model.</summary>
    /// <remarks>Register them with
    /// <see cref="EventReactionServiceCollectionExtensions.AddEventReactions{TContext, TModule}"/>.
    /// Where the save coordinator is installed without that registration, a save fails; where it is
    /// not installed, nothing dispatches events. With that registration and without this
    /// declaration, a save fails too where EF's dependency injection built the context's options;
    /// on options built by hand, the events stay unhandled without an error.</remarks>
    /// <param name="model">The model being built.</param>
    /// <returns>The same model builder, for chaining.</returns>
    public static ModelBuilder HasEventReactions(this ModelBuilder model) =>
        model.HasSaveCapability(
            EventReactionServiceCollectionExtensions.CapabilityKey,
            nameof(EventReactionServiceCollectionExtensions.AddEventReactions)
        );
}
