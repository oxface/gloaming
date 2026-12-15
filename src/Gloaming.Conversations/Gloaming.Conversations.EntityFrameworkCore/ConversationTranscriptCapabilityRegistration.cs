using Gloaming.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Registers the save guard for the visible transcript with the save coordinator.</summary>
public static class ConversationTranscriptCapabilityRegistration
{
    /// <summary>Registers validation for one context; the scoped context installs ConfigureGloamingCapabilities.</summary>
    /// <remarks>The first registration of this capability for a context wins; later calls are ignored.</remarks>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">Returns the context's admitted partition key. It is called only when a save inserts an entry.</param>
    public static IServiceCollection AddConversationTranscriptValidation<TContext>(
        this IServiceCollection services,
        Func<TContext, string> partitionKey
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(partitionKey);

        return services.TryAddGloamingCapability<TContext>(
            ConversationTranscriptModelExtensions.CapabilityKey,
            CapabilityPhase.Validate,
            (_, context) =>
                PartitionedRecords.ValidateTracked<ConversationEntry>(
                    context,
                    record => record.PartitionKey,
                    () => partitionKey(context)
                )
        );
    }
}
