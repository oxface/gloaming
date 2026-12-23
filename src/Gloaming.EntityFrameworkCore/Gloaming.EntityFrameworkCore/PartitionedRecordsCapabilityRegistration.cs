using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// Registers the save guard for partitioned records, such as agent history, agent checkpoints and
/// conversation transcripts, with the save coordinator.
/// </summary>
public static class PartitionedRecordsCapabilityRegistration
{
    /// <summary>
    /// Registers validation of every tracked <see cref="IPartitionedRecord"/> for one context and
    /// installs the save coordinator that runs it.
    /// </summary>
    /// <remarks>
    /// Every partitioned record the context inserts must belong to the one partition
    /// <paramref name="partitionKey"/> returns, and no tracked one may be modified or deleted. The
    /// first registration for a context wins; later calls are ignored.
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">
    /// Returns the context's admitted partition key. It is called once per save, and only when the
    /// save inserts a partitioned record; its result must pass
    /// <see cref="PartitionedRecords.RequireKey"/>.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddPartitionedRecordsValidation<TContext>(
        this IServiceCollection services,
        Func<TContext, string> partitionKey
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(partitionKey);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ISaveCapability<TContext>>(
                new Guard<TContext>(partitionKey)
            )
        );
        return services.InstallSaveCoordinator<TContext>();
    }

    private sealed class Guard<TContext>(Func<TContext, string> partitionKey)
        : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => PartitionedRecords.CapabilityKey;

        public CapabilityPhase Phase => CapabilityPhase.Validate;

        public void Run(TContext context) =>
            PartitionedRecords.ValidateTracked(context, () => partitionKey(context));
    }
}
