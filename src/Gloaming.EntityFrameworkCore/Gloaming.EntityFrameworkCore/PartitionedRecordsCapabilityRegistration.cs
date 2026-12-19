using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// Registers the save guard for partitioned records, such as agent history, agent checkpoints and
/// conversation transcripts, with the save coordinator.
/// </summary>
public static class PartitionedRecordsCapabilityRegistration
{
    /// <summary>
    /// Registers validation of every tracked <see cref="IPartitionedRecord"/> for one context; the
    /// scoped context installs ConfigureGloamingCapabilities.
    /// </summary>
    /// <remarks>
    /// Every partitioned record the context inserts must belong to the one partition
    /// <paramref name="partitionKey"/> returns. The first registration for a context wins; later
    /// calls are ignored.
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">
    /// Returns the context's admitted partition key. It is called only when a save inserts a
    /// partitioned record.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddPartitionedRecordsValidation<TContext>(
        this IServiceCollection services,
        Func<TContext, string> partitionKey
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(partitionKey);

        return services.TryAddGloamingCapability<TContext>(
            PartitionedRecords.CapabilityKey,
            CapabilityPhase.Validate,
            (_, context) => PartitionedRecords.ValidateTracked(context, () => partitionKey(context))
        );
    }
}
